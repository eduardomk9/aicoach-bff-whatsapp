namespace AiCoachBff.Api.Services;

/// <summary>
/// Consumidor da fila durável (R25): visibility-timeout cobre o processamento (a espera
/// do coach ~3min nunca solta a mensagem pra outra réplica no meio do turno); sucesso
/// (ou reentrega já dedupada na porta) = DELETE; falha = ABANDON (visibility zero, a
/// mensagem volta) até MaxDequeueCount tentativas, depois PARK (delete + log — Storage
/// Queue não tem DLQ; parked é veneno crônico e não transiente). Envelope venenoso
/// (nunca parsea) é park de primeira: retry não consertaria JSON quebrado.
/// </summary>
public sealed class InboundQueueWorker(
    IInboundQueueTransport transport,
    IServiceScopeFactory scopes,
    QueueOptions options,
    ILogger<InboundQueueWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Worker da fila {Queue} de pé (visibility={Visibility}s, park após {MaxDequeueCount} tentativas).",
            options.QueueName, options.VisibilityTimeoutSeconds, options.MaxDequeueCount);

        while (!stoppingToken.IsCancellationRequested)
        {
            IReadOnlyList<InboundQueueMessage> received;
            try
            {
                received = await transport.ReceiveAsync(
                    maxMessages: 1,
                    visibility: TimeSpan.FromSeconds(options.VisibilityTimeoutSeconds),
                    cancellationToken: stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return; // shutdown limpo
            }
            catch (Exception exception)
            {
                // Fila fora (Azurite parou, rede): poll continua — a mensagem segue na fila.
                logger.LogWarning(exception, "Poll da fila {Queue} falhou — nova tentativa em {Delay}s.",
                    options.QueueName, options.PollDelaySeconds);
                await DelaySafeAsync(stoppingToken);
                continue;
            }

            if (received.Count == 0)
            {
                await DelaySafeAsync(stoppingToken);
                continue;
            }

            foreach (var message in received)
            {
                await ProcessAsync(message, stoppingToken);
            }
        }
    }

    /// <summary>Um turno da fila. Público pro teste (a suíte prova retry/park SEM Azurite).</summary>
    public async Task ProcessAsync(InboundQueueMessage message, CancellationToken cancellationToken)
    {
        var envelope = InboundEnvelopeCodec.TryDeserialize(message.Body);
        if (envelope is null)
        {
            logger.LogError("Envelope venenoso na fila (dequeue {DequeueCount}): park imediato — JSON não volta a parsear.", message.DequeueCount);
            await ParkAsync(message, cancellationToken, motivo: "envelope-venenoso");
            return;
        }

        try
        {
            using var scope = scopes.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<WebhookService>();
            await service.HandleAsync(envelope.Message, envelope.ProfileName);
            await transport.DeleteAsync(message.Id, message.PopReceipt, cancellationToken);
        }
        catch (Exception exception)
        {
            if (message.DequeueCount >= options.MaxDequeueCount)
            {
                logger.LogError(exception, "Mensagem {MessageId} falhou {DequeueCount}x — PARK (fora da fila).",
                    message.Id, message.DequeueCount);
                await ParkAsync(message, cancellationToken, motivo: "retries-esgotados");
                return;
            }

            // Abandon: visibility zero — volta AGORA, o retry é da MESMA mensagem (o
            // DequeueCount aumenta a cada pop: a régua MaxDequeueCount é cumulativa).
            logger.LogWarning(exception, "Mensagem {MessageId} falhou (tentativa {DequeueCount}/{MaxDequeueCount}) — abandon.",
                message.Id, message.DequeueCount, options.MaxDequeueCount);
            await transport.AbandonAsync(message.Id, message.PopReceipt, cancellationToken);
        }
    }

    private async Task ParkAsync(InboundQueueMessage message, CancellationToken cancellationToken, string motivo)
    {
        try
        {
            await transport.DeleteAsync(message.Id, message.PopReceipt, cancellationToken);
            logger.LogError("Mensagem {MessageId} park ({Motivo}) — saiu da fila com o body original em log para resgate manual.",
                message.Id, motivo);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Park da mensagem {MessageId} falhou — volta no próximo visibility timeout.", message.Id);
        }
    }

    private async Task DelaySafeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(options.PollDelaySeconds), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // shutdown — o while checa o token na próxima volta
        }
    }
}
