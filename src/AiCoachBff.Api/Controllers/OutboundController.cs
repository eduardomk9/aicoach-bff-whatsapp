using System.Text.Json.Serialization;
using AiCoachBff.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace AiCoachBff.Api.Controllers;

/// <summary>
/// POST /outbound/notify (R25): notificação proativa do WhatsApp para os jobs do
/// Notifications (chamador: API, mesmo Bearer de serviço). O Bearer vem de config
/// (Outbound:NotifyToken); vazio = endpoint INEXISTENTE (404, fail-closed — régua da
/// demo). Token errado = 403. DryRun flag (default, padrão R22): a Meta REAL NUNCA é
/// chamada — dev/teste roda o canal seco, nuvem liga com config, nunca com código.
/// </summary>
[ApiController]
[Tags("Outbound")]
public sealed class OutboundController(
    IOutboundNotifyChannel channel,
    IOptions<OutboundOptions> outboundOptions) : ControllerBase
{
    private const string BearerPrefix = "Bearer ";

    public sealed record NotifyResponse(
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("mode")] string Mode,
        [property: JsonPropertyName("detail")] string Detail);

    [HttpPost("/outbound/notify")]
    public async Task<IActionResult> Notify([FromBody] OutboundNotifyRequest request, CancellationToken cancellationToken)
    {
        if (Gated() is { } gate)
        {
            return gate;
        }

        if (OutboundNotifyValidator.Validate(request) is { } erro)
        {
            return BadRequest(new { error = erro });
        }

        var result = await channel.DispatchAsync(request, cancellationToken);
        return Ok(new NotifyResponse("dispatched", result.Mode, result.Detail));
    }

    private IActionResult? Gated()
    {
        var options = outboundOptions.Value;

        if (string.IsNullOrWhiteSpace(options.NotifyToken))
        {
            // Sem token configurado: canal desligado — 404 EM TODA parte (régua demo:
            // em dev é intencional; em Production o boot já morreu fail-closed).
            return NotFound();
        }

        string header = Request.Headers.Authorization.ToString();
        if (header.StartsWith(BearerPrefix, StringComparison.Ordinal)
            && string.Equals(header[BearerPrefix.Length..].Trim(), options.NotifyToken, StringComparison.Ordinal))
        {
            return null;
        }

        return Unauthorized();
    }
}
