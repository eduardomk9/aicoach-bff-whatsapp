using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Storage.Queues;

namespace AiCoachBff.Api.Services;

/// <summary>
/// Fila durável do webhook (R25): o container tem min replicas=0 e reinicia sempre —
/// o processamento só-em-memória perdia a mensagem (a Meta NÃO re-entrega o que recebeu
/// 200). Decisão do dono: Azure Storage Queue — o webhook ENFILEIRA a mensagem crua
/// ANTES de processar e responde o ack imediatamente; o worker consome com
/// visibility-timeout, falha = mensagem VOLTA (abandon), com retry antes de park
/// (deletada com log — Storage Queue não tem DLQ). Azurite é o padrão de dev (os
/// adapters de Blob provaram contra ele no R23). Feature flag Queue:Enabled: desligada
/// (default) o comportamento continua in-line/background com Task, igual ao R20.
/// </summary>
public sealed record InboundEnvelope(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("message")] InboundMessage Message,
    [property: JsonPropertyName("profileName")] string? ProfileName);

/// <summary>O envelope é JSON EXPLÍCITO (contrato armazenado na fila tem que ser
/// estável entre versões — JsonPropertyName igual aos records do webhook).</summary>
public static class InboundEnvelopeCodec
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static string Serialize(InboundEnvelope envelope)
    {
        return JsonSerializer.Serialize(envelope, Json);
    }

    /// <summary>Nulo = envelope venenoso (nunca vai parsear) — quem chama decide park.</summary>
    public static InboundEnvelope? TryDeserialize(string body)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<InboundEnvelope>(body, Json);
            if (envelope is null
                || envelope.Version != CurrentVersion
                || envelope.Message is null
                || string.IsNullOrWhiteSpace(envelope.Message.Id)
                || string.IsNullOrWhiteSpace(envelope.Message.From))
            {
                return null;
            }

            return envelope;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>A porta do webhook: enfileira uma mensagem recebida (ack &lt;10s permanece —
/// o enqueue cabe no ack; a espera do LLM já rodava em background e segue).</summary>
public interface IInboundQueue
{
    Task EnqueueAsync(InboundMessage message, string? profileName, CancellationToken cancellationToken);
}

/// <summary>Flag DESLIGADA (default): o comportamento do R20 — fire-and-forget em Task.
/// Serviço escopo-transiente (o WebhookService é scoped; o controller injeta via scope).</summary>
public sealed class InlineInboundQueue(IServiceScopeFactory scopes, ILogger<InlineInboundQueue> logger) : IInboundQueue
{
    public Task EnqueueAsync(InboundMessage message, string? profileName, CancellationToken cancellationToken)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopes.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<WebhookService>();
                await service.DeliveryAsync(message, profileName);
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Processamento in-line de {MessageId} falhou.", message.Id);
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }
}

/// <summary>Flag LIGADA: a mensagem crua (envelope versionado) vai para a Storage Queue
/// ANTES de qualquer processamento. Falha de enqueue PROPAGA — o webhook responde 5xx e
/// a Meta re-entrega (é exatamente o contrato que não perde mensagem).</summary>
public sealed class StorageInboundQueue(IInboundQueueTransport transport, ILogger<StorageInboundQueue> logger) : IInboundQueue
{
    public async Task EnqueueAsync(InboundMessage message, string? profileName, CancellationToken cancellationToken)
    {
        var envelope = new InboundEnvelope(InboundEnvelopeCodec.CurrentVersion, message, profileName);
        var body = InboundEnvelopeCodec.Serialize(envelope);
        await transport.SendAsync(body, cancellationToken);
        logger.LogInformation("Mensagem {MessageId} enfileirada ({Bytes} bytes).", message.Id, body.Length);
    }
}

/// <summary>Mensagem recebida da fila (receipt do Graph é o par id+popReceipt — toda
/// operação de delete/abandon exige os dois).</summary>
public sealed record InboundQueueMessage(string Id, string PopReceipt, int DequeueCount, string Body);

/// <summary>Contrato de transporte da fila, mockável: a lógica do worker (retry, park,
/// poison) é testada SEM Azurite; o transporte real é provado contra ele (opt-in).</summary>
public interface IInboundQueueTransport
{
    Task SendAsync(string body, CancellationToken cancellationToken);

    Task<IReadOnlyList<InboundQueueMessage>> ReceiveAsync(int maxMessages, TimeSpan visibility, CancellationToken cancellationToken);

    Task DeleteAsync(string id, string popReceipt, CancellationToken cancellationToken);

    /// <summary>Abandon = visibility timeout ZERADO: a mensagem volta AGORA para a fila.</summary>
    Task AbandonAsync(string id, string popReceipt, CancellationToken cancellationToken);
}

/// <summary>Nada de connection string no código — vem de config/user-secrets/secretref
/// (azurite em dev: a devstoreaccount1 do Azurite é chave pública conhecida).</summary>
public sealed class StorageInboundQueueTransport(QueueServiceClient client, string queueName) : IInboundQueueTransport
{
    private readonly QueueClient _queue = client.GetQueueClient(queueName);

    public async Task SendAsync(string body, CancellationToken cancellationToken)
    {
        await _queue.SendMessageAsync(body, cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlyList<InboundQueueMessage>> ReceiveAsync(
        int maxMessages, TimeSpan visibility, CancellationToken cancellationToken)
    {
        var response = await _queue.ReceiveMessagesAsync(
            maxMessages: maxMessages, visibilityTimeout: visibility, cancellationToken: cancellationToken);

        var messages = new List<InboundQueueMessage>();
        foreach (var message in response.Value)
        {
            messages.Add(new InboundQueueMessage(
                message.MessageId,
                message.PopReceipt,
                (int)message.DequeueCount,
                message.Body.ToString()));
        }

        return messages;
    }

    public async Task DeleteAsync(string id, string popReceipt, CancellationToken cancellationToken)
    {
        await _queue.DeleteMessageAsync(id, popReceipt, cancellationToken);
    }

    public async Task AbandonAsync(string id, string popReceipt, CancellationToken cancellationToken)
    {
        await _queue.UpdateMessageAsync(id, popReceipt, visibilityTimeout: TimeSpan.Zero, cancellationToken: cancellationToken);
    }
}
