using System.Text.Json.Serialization;

namespace AiCoachBff.Api.Services;

/// <summary>
/// Notificação proativa (R25): o POST /outbound/notify recebe o pedido dos jobs do
/// Notifications (via API, mesmo Bearer de serviço) e desenha no WhatsApp. Janela de
/// 24h: quem conhece o estado da conversa é o CHAMADOR — texto livre é a saída dentro
/// da janela; a mensagem de TEMPLATE é a saída fora dela (a template PRÉ-APROVADA
/// paga a janela, é o único caminho que o Graph aceita lá fora). Payload com os dois?
/// O texto vence (o chamador afirma estar dentro — mandar template junto é dado morto).
/// SEM dicionário de texto no código: kind/template/params são valores OPAQUES
/// repassados — a semântica mora com quem publica a template (dono/Notifications),
/// o BFF só impõe o contrato do Graph.
/// </summary>
public sealed record OutboundNotifyRequest(
    [property: JsonPropertyName("userId")] int UserId,
    [property: JsonPropertyName("waId")] string WaId,
    [property: JsonPropertyName("kind")] string? Kind,
    [property: JsonPropertyName("text")] string? Text,
    [property: JsonPropertyName("template")] OutboundNotifyTemplate? Template);

/// <summary>Template pré-aprovada da Meta (mensagem FORA da janela). language é OBRIGATÓRIO
/// no Graph (ex.: pt_BR — o código da template define); params entram no body.</summary>
public sealed record OutboundNotifyTemplate(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("language")] string Language,
    [property: JsonPropertyName("params")] string[]? Params);

/// <summary>Resultado do despacho. Mode: "sent" (Graph real) ou "dry-run" (flag R22 —
/// nada saiu, só log).</summary>
public sealed record OutboundNotifyResult(string Mode, string Detail);

/// <summary>Validação canônica do pedido: userId &gt; 0, waId canônico com DDD, e OU
/// texto OU template (template exige name e language; params são texto puro).</summary>
/// <returns>Mensagem de erro canônica, ou nulo se o pedido é válido.</returns>
public static class OutboundNotifyValidator
{
    public static string? Validate(OutboundNotifyRequest request)
    {
        if (request.UserId <= 0 || request.UserId > int.MaxValue)
        {
            return "userId obrigatório (inteiro maior que zero).";
        }

        var waId = request.WaId ?? string.Empty;
        if (waId.Length < 10 || waId.Length > 15 || waId.Any(c => !char.IsDigit(c)))
        {
            return "waId obrigatório no formato canônico 5541999998888 (10-15 dígitos).";
        }

        if (string.IsNullOrWhiteSpace(request.Text) && request.Template is null)
        {
            return "Informe text (dentro da janela 24h) ou template (fora dela) — os dois vazios não despacha nada.";
        }

        if (request.Template is { } template)
        {
            if (string.IsNullOrWhiteSpace(template.Name) || string.IsNullOrWhiteSpace(template.Language))
            {
                return "Template exige name e language (ex.: pt_BR) — o Graph rejeita sem os dois.";
            }

            // Texto do Graph por parâmetro tem teto 1024 (régua da caption do MetaClient).
            if (template.Params is { } @params && @params.Any(p => string.IsNullOrEmpty(p) || p.Length > 1024))
            {
                return "Params da template: texto de 1 a 1024 chars.";
            }
        }

        return null;
    }
}

/// <summary>Canal de despacho — a flag decide a instância; NENHUM código chama a Meta
/// direto daqui (padrão do sink do webhook: esteira não conhece o Graph).</summary>
public interface IOutboundNotifyChannel
{
    Task<OutboundNotifyResult> DispatchAsync(OutboundNotifyRequest request, CancellationToken cancellationToken);
}

/// <summary>Canal REAL: Graph (texto dentro da janela, template fora dela). Só na nuvem
/// com Outbound:DryRun=false — dev/teste roda o dry-run, e o teste prova o canal real
/// contra MOCK de IMetaClient (nenhum número/secret real existe no código).</summary>
public sealed class MetaNotifyChannel(IMetaClient meta) : IOutboundNotifyChannel
{
    public async Task<OutboundNotifyResult> DispatchAsync(OutboundNotifyRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Text) && request.Template is null)
        {
            throw new InvalidOperationException("Pedido sem text e sem template — nada a despachar.");
        }

        if (!string.IsNullOrWhiteSpace(request.Text))
        {
            await meta.SendTextAsync(request.WaId, request.Text, cancellationToken);
            return new OutboundNotifyResult("sent", "text");
        }

        var template = request.Template!;
        await meta.SendTemplateAsync(request.WaId, template.Name, template.Language, template.Params, cancellationToken);
        return new OutboundNotifyResult("sent", $"template:{template.Name}");
    }
}

/// <summary>Canal DRY-RUN (default, padrão R22): nada toca na Meta — o despacho existe,
/// é logado e devolve mode=dry-run. A troca pra channel real é CONFIG (DryRun=false),
/// nunca código.</summary>
public sealed class DryRunNotifyChannel(ILogger<DryRunNotifyChannel> logger) : IOutboundNotifyChannel
{
    public Task<OutboundNotifyResult> DispatchAsync(OutboundNotifyRequest request, CancellationToken cancellationToken)
    {
        var destino = !string.IsNullOrWhiteSpace(request.Text) ? "text" : $"template:{request.Template!.Name}";
        logger.LogInformation(
            "DRY-RUN notify (a Meta REAL NÃO foi chamada): userId={UserId} waId={WaId} kind={Kind} destino={Destino}.",
            request.UserId, request.WaId, request.Kind ?? "-", destino);
        return Task.FromResult(new OutboundNotifyResult("dry-run", destino));
    }
}
