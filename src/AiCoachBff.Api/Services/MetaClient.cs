using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace AiCoachBff.Api.Services;

/// <summary>Contrato do cliente Graph (WhatsApp Cloud API). Mockável nos testes.</summary>
public interface IMetaClient
{
    /// <summary>Manda mensagem de texto (divide se passar de 4096 chars).</summary>
    Task SendTextAsync(string waId, string body, CancellationToken cancellationToken);

    /// <summary>Manda documento nativo (PDF) pelo media_id já subido. Caption nula/vazia não vai no payload.</summary>
    Task SendDocumentAsync(string waId, string mediaId, string fileName, string? caption, CancellationToken cancellationToken);

    /// <summary>Manda imagem nativa pelo media_id já subido.</summary>
    Task SendImageAsync(string waId, string mediaId, string? caption, CancellationToken cancellationToken);

    /// <summary>Sube bytes de mídia e devolve o media_id do Graph.</summary>
    Task<string> UploadMediaAsync(byte[] content, string contentType, CancellationToken cancellationToken);

    /// <summary>Baixa mídia inbound pelo id do Graph, com limite de bytes.</summary>
    Task<MediaDownload> DownloadMediaAsync(string mediaId, CancellationToken cancellationToken);

    /// <summary>Mensagem de TEMPLATE pré-aprovada (R25 — FORA da janela de 24h: é o
    /// único caminho que o Graph aceita lá fora). params entram no body como parâmetros
    /// de TEXTO, na ordem definida pela template publicada.</summary>
    Task SendTemplateAsync(string waId, string templateName, string language, string[]? parameters, CancellationToken cancellationToken);
}

/// <summary>
/// Cliente do WhatsApp Cloud API (Meta) — R20 F2, caminho direto sem BSP
/// (docs\whatsapp-pdf.md da API fixa o contrato: POST /{PHONE_NUMBER_ID}/messages;
/// mídia vai primeiro no POST /{PHONE_NUMBER_ID}/media e o document fala media_id).
/// Janela de 24h: toda resposta do coach segue uma mensagem recebida do usuário —
/// free-form sempre aberta; template proativo é follow-up.
/// </summary>
public sealed partial class MetaClient : IMetaClient
{
    public const string HttpClientName = "meta";

    // WhatsApp text body aceita até 4096 chars por mensagem (Graph rejeita acima).
    private const int MaxTextLength = 4096;

    // Graph rejeita caption acima de 1024 chars (contrato docs\whatsapp-pdf.md:58 da
    // API) — rejeição DEPOIS do upload sucedido perderia o anexo pago e o texto inteiro.
    public const int MaxCaptionLength = 1024;

    private readonly HttpClient _http;
    private readonly MetaOptions _meta;
    private readonly ILogger<MetaClient> _logger;

    public MetaClient(HttpClient http, MetaOptions meta, ILogger<MetaClient> logger)
    {
        _http = http;
        _meta = meta;
        _logger = logger;
    }

    private Uri MessagesUrl =>
        new($"https://graph.facebook.com/{_meta.ApiVersion}/{_meta.PhoneNumberId}/messages");

    private JsonSerializerOptions Json() => new()
    {
        // Outbound sem policy: os payloads anonymous já declaram as chaves em
        // snake_case literal (messaging_product, preview_url, recipient_type).
        PropertyNamingPolicy = null,
    };

    public async Task SendTextAsync(string waId, string body, CancellationToken cancellationToken)
    {
        // Mensagens de resposta do coach podem passar de 4096? O relatório resume; mas
        // o guardrail: dividir em blocos de no máximo o limite antes de mandar.
        var blocos = SplitText(body);
        foreach (var bloco in blocos)
        {
            var payload = new { messaging_product = "whatsapp", recipient_type = "individual", to = waId, type = "text", text = new { preview_url = false, body = bloco } };
            await PostJsonAsync(payload, cancellationToken);
        }
    }

    public async Task SendDocumentAsync(string waId, string mediaId, string fileName, string? caption, CancellationToken cancellationToken)
    {
        var cap = CapCaption(caption);
        object document = string.IsNullOrEmpty(cap)
            ? new { id = mediaId, filename = fileName }
            : new { id = mediaId, filename = fileName, caption = cap };
        var payload = new { messaging_product = "whatsapp", to = waId, type = "document", document };
        await PostJsonAsync(payload, cancellationToken);
    }

    public async Task SendImageAsync(string waId, string mediaId, string? caption, CancellationToken cancellationToken)
    {
        var cap = CapCaption(caption);
        object image = string.IsNullOrEmpty(cap)
            ? new { id = mediaId }
            : new { id = mediaId, caption = cap };
        var payload = new { messaging_product = "whatsapp", to = waId, type = "image", image };
        await PostJsonAsync(payload, cancellationToken);
    }

    public async Task SendTemplateAsync(string waId, string templateName, string language, string[]? parameters, CancellationToken cancellationToken)
    {
        // Parâmetros TEXT na ordem da template publicada (o BFF tem zero semântica:
        // name/language/params são valores opacos do chamador — Notifications).
        object[]? componentes = parameters is { Length: > 0 }
            ? new object[]
            {
                new
                {
                    type = "body",
                    parameters = parameters.Select(p => new { type = "text", text = p }).ToArray(),
                },
            }
            : null;

        var template = componentes is null
            ? (object)new { name = templateName, language = new { code = language } }
            : new { name = templateName, language = new { code = language }, components = componentes };
        var payload = new { messaging_product = "whatsapp", to = waId, type = "template", template };
        await PostJsonAsync(payload, cancellationToken);
    }

    public async Task<string> UploadMediaAsync(byte[] content, string contentType, CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(file, "file", "arquivo");
        form.Add(new StringContent("whatsapp"), "messaging_product");

        var url = new Uri($"https://graph.facebook.com/{_meta.ApiVersion}/{_meta.PhoneNumberId}/media");
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _meta.AccessToken);

        using var response = await _http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadFromJsonAsync<GraphMediaResponse>(Json(), cancellationToken);
        _logger.LogInformation("Upload de mídia ok ({Bytes} bytes, {Type}).", content.Length, contentType);
        return body?.Id ?? throw new InvalidOperationException("Graph não devolveu media_id no upload.");
    }

    private const int MaxInboundMediaBytes = 15 * 1024 * 1024;

    public async Task<MediaDownload> DownloadMediaAsync(string mediaId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mediaId) || mediaId.Any(char.IsWhiteSpace))
        {
            throw new InvalidOperationException("Media id inválido.");
        }

        using var lookupRequest = new HttpRequestMessage(HttpMethod.Get,
            $"https://graph.facebook.com/{_meta.ApiVersion}/{mediaId}");
        lookupRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _meta.AccessToken);
        using var lookupResponse = await _http.SendAsync(lookupRequest, cancellationToken);
        lookupResponse.EnsureSuccessStatusCode();
        using var lookup = await JsonDocument.ParseAsync(
            await lookupResponse.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var url = lookup.RootElement.GetProperty("url").GetString();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var mediaUri) || !AllowedMediaUri(mediaUri))
        {
            throw new InvalidOperationException("URL de mídia não confiável.");
        }

        var mime = lookup.RootElement.TryGetProperty("mime_type", out var mimeElement)
            ? mimeElement.GetString() ?? "application/octet-stream"
            : "application/octet-stream";
        if (lookup.RootElement.TryGetProperty("file_size", out var sizeElement)
            && sizeElement.TryGetInt64(out var declaredSize)
            && declaredSize > MaxInboundMediaBytes)
        {
            throw new InvalidOperationException("Mídia acima do limite de 15 MB.");
        }

        using var mediaRequest = new HttpRequestMessage(HttpMethod.Get, mediaUri);
        mediaRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _meta.AccessToken);
        using var response = await _http.SendAsync(mediaRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxInboundMediaBytes)
        {
            throw new InvalidOperationException("Mídia acima do limite de 15 MB.");
        }

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var target = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (target.Length + read > MaxInboundMediaBytes)
            {
                throw new InvalidOperationException("Mídia acima do limite de 15 MB.");
            }

            target.Write(buffer, 0, read);
        }

        return new MediaDownload(target.ToArray(), mime, null);
    }

    private static bool AllowedMediaUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        return host.EndsWith(".facebook.com", StringComparison.Ordinal)
            || host.EndsWith(".fbcdn.net", StringComparison.Ordinal)
            || host.EndsWith(".fbsbx.com", StringComparison.Ordinal)
            || host.EndsWith(".whatsapp.net", StringComparison.Ordinal);
    }

    /// <summary>
    /// A assinatura HMAC-SHA256 do body do webhook (X-Hub-Signature-256) com o App Secret —
    /// primeira parede do webhook: só a Meta consegue assinar.
    /// </summary>
    public static string Signature(byte[] body, string appSecret)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(appSecret));
        return "sha256=" + Convert.ToHexString(hmac.ComputeHash(body)).ToLowerInvariant();
    }

    /// <summary>
    /// Clamps da caption no limite do Graph (1024): corta em fronteira segura de par
    /// surrogado (emoji) antes de anexar "…". É aqui, na fronteira BFF→Graph, que o
    /// contrato é imposto — cobre document e imagem de uma vez. Nulo/vazio passa.
    /// </summary>
    public static string? CapCaption(string? caption)
    {
        if (string.IsNullOrEmpty(caption) || caption.Length <= MaxCaptionLength)
        {
            return caption;
        }

        var cut = MaxCaptionLength - 1; // espaço para o "…" (o sufixo conta no total)
        if (char.IsHighSurrogate(caption[cut - 1]))
        {
            cut--; // o par (high+low) ia ficar rachado na costura
        }

        return string.Concat(caption.AsSpan(0, cut).TrimEnd(), "…");
    }

    private async Task PostJsonAsync(object payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, MessagesUrl)
        {
            Content = JsonContent.Create(payload, null, Json()),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _meta.AccessToken);

        using var response = await _http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        _logger.LogInformation("Mensagem entregue no Graph ({Status}).", (int)response.StatusCode);

        // Delay mínimo anti-explosão de ordem: blocos em sequência (o WhatsApp
        // entrega fora de ordem raramente; sem delay a resposta é igual).
    }

    /// <summary>
    /// Fatia em blocos de ≤4096 chars SEM rachar par surrogado na costura (emoji com o
    /// corte em cima da costura viraria � na conversão JSON — mojibake visível).
    /// </summary>
    public static IEnumerable<string> SplitText(string body)
    {
        if (body.Length <= MaxTextLength)
        {
            yield return body;
            yield break;
        }

        var offset = 0;
        while (offset < body.Length)
        {
            var size = Math.Min(MaxTextLength, body.Length - offset);
            if (size >= 2 && offset + size < body.Length && char.IsHighSurrogate(body[offset + size - 1]))
            {
                size--; // o pair (high+low) passa inteiro pro bloco seguinte
            }

            yield return body.Substring(offset, size);
            offset += size;
        }
    }

    // O Graph devolve {"id":"..."} em minúsculo e o Json() é case-sensitive (sem policy):
    // sem o nome explícito o Id vinha null e TODA entrega de PDF/imagem degradava pra texto.
    private sealed record GraphMediaResponse([property: System.Text.Json.Serialization.JsonPropertyName("id")] string? Id);
}
