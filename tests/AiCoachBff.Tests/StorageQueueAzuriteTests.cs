using AiCoachBff.Api.Services;
using Azure.Storage.Queues;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace AiCoachBff.Tests;

/// <summary>
/// Transporte REAL de Storage Queue contra o Azurite (http://127.0.0.1:10001 — a porta
/// de QUEUE do Azurite, conta dev). Opt-in como no R23: roda só com
/// AICOACH_BFF_AZURITE=1 e o Azurite de pé — integração local descartável, nunca nuvem:
///   npm install azurite --prefix jobs/tmp/azurite-deps
///   node jobs/tmp/azurite-deps/node_modules/azurite/bundle/start.js --queuePort 10001 --location jobs/tmp/azurite-data
/// </summary>
public sealed class StorageQueueAzuriteTests(ITestOutputHelper output)
{
    private const string ConnectionString =
        "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;"
        + "AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/"
        + "K1SZFPTOtr/KBHBeksoGMGw==;QueueEndpoint=http://127.0.0.1:10001/devstoreaccount1;";

    [Fact]
    public async Task TransporteReal_Enqueue_Receive_Delete_NaFila()
    {
        if (Environment.GetEnvironmentVariable("AICOACH_BFF_AZURITE") != "1")
        {
            output.WriteLine("SKIP: AICOACH_BFF_AZURITE != 1 (integracao Azurite e opt-in).");
            return;
        }

        // Port-probe honesto: env ligada + Azurite de pé ou FALHA (não passa calando).
        var service = new QueueServiceClient(ConnectionString);
        var (available, probeError) = await ProbeAsync(service);
        available.Should().BeTrue(
            "AICOACH_BFF_AZURITE=1 exige o Azurite de pé em 127.0.0.1:10001 ({0})", probeError);

        var queueName = $"r25-azurite-{Guid.NewGuid():N}";
        const int maxName = 63;
        if (queueName.Length > maxName)
        {
            queueName = queueName[..maxName];
        }

        await service.CreateQueueAsync(queueName);
        try
        {
            var transport = new StorageInboundQueueTransport(service, queueName);

            // Enqueue (a porta do webhook) x2, em DUAS instâncias de transporte = restart
            // do container: a réplica que sobe depois lê o que a anterior enfileirou.
            var original = new InboundEnvelope(
                InboundEnvelopeCodec.CurrentVersion,
                new(From: "5541999998888", Id: "wamid.azurite-1", Type: "text", Text: new InboundText("treino da fila")),
                ProfileName: "Eduardo");
            await transport.SendAsync(InboundEnvelopeCodec.Serialize(original), CancellationToken.None);
            await new StorageInboundQueueTransport(service, queueName)
                .SendAsync(InboundEnvelopeCodec.Serialize(original), CancellationToken.None);

            // Receive com visibility timeout: os 2 vêm, na ordem do enqueue.
            var lote = await transport.ReceiveAsync(2, TimeSpan.FromSeconds(30), CancellationToken.None);
            lote.Should().HaveCount(2);
            var primeira = InboundEnvelopeCodec.TryDeserialize(lote[0].Body);
            primeira!.Message.Id.Should().Be("wamid.azurite-1");
            lote.All(m => m.DequeueCount == 1).Should().BeTrue();

            // Visibility timeout: quem NÃO é deletado desaparece do pop seguinte —
            // e volta depois (abandon = deixar o timeout vencer; aqui delete o 1º).
            await transport.DeleteAsync(lote[0].Id, lote[0].PopReceipt, CancellationToken.None);
            var vazio = await transport.ReceiveAsync(10, TimeSpan.FromSeconds(30), CancellationToken.None);
            vazio.Should().BeEmpty("o sobrevivente está NO VISIBILITY TIMEOUT de 30s");

            // Abandon: visibility ZERO — a mensagem volta AGORA (contrato do worker).
            await transport.AbandonAsync(lote[1].Id, lote[1].PopReceipt, CancellationToken.None);
            var volta = await transport.ReceiveAsync(10, TimeSpan.FromSeconds(30), CancellationToken.None);
            volta.Should().ContainSingle("abandon devolve a mensagem imediatamente");
            volta[0].Id.Should().Be(lote[1].Id);
            volta[0].DequeueCount.Should().Be(2, "cada pop incrementa o contador (régua do park)");
        }
        finally
        {
            await service.DeleteQueueAsync(queueName);
        }
    }

    private static async Task<(bool, string)> ProbeAsync(QueueServiceClient service)
    {
        try
        {
            await service.GetPropertiesAsync();
            return (true, string.Empty);
        }
        catch (Exception exception)
        {
            return (false, exception.GetType().Name + ": " + exception.Message);
        }
    }
}
