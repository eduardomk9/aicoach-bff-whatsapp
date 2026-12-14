using System.Text;
using AiCoachBff.Api.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace AiCoachBff.Tests;

/// <summary>
/// Ponta-a-ponta da fila durável (R25) SEM Azurite: POST /webhook com Queue:Enabled=true
/// enfileira a mensagem CRUA (nada processa no ato) e o WORKER consome — a resposta do
/// coach sai pela Meta exatamente como antes (a esteira é a mesma). Transporte = FAKE
/// (o real contra Azurite é opt-in); flag LIGADA é o desenho da nuvem, DESLIGADA segue
/// o comportamento in-line do R20 provado na suíte padrão.
/// </summary>
public sealed class WebhookQueueEndToEndTests(WebApplicationFactory<global::Program> factory)
    : IClassFixture<WebApplicationFactory<global::Program>>
{
    private static readonly string Payload =
        """
        {
          "object": "whatsapp_business_account",
          "entry": [{
            "id": "WABA-1",
            "changes": [{
              "field": "messages",
              "value": {
                "messaging_product": "whatsapp",
                "contacts": [{ "profile": { "name": "Eduardo" }, "wa_id": "5541999998888" }],
                "messages": [{ "from": "5541999998888", "id": "wamid.fila-1", "timestamp": "1731500000", "type": "text", "text": { "body": "oi coach" } }]
              }
            }]
          }]
        }
        """;

    private sealed class FakeTransport : IInboundQueueTransport
    {
        public List<InboundQueueMessage> Recebidas { get; } = [];
        public List<string> Deletados { get; } = [];

        public InboundQueueMessage? Ultima;

        public Task SendAsync(string body, CancellationToken cancellationToken)
        {
            var message = new InboundQueueMessage($"msg-{Recebidas.Count + 1}", $"receipt-{Recebidas.Count + 1}", 1, body);
            Recebidas.Add(message);
            Ultima = message;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<InboundQueueMessage>> ReceiveAsync(
            int maxMessages, TimeSpan visibility, CancellationToken cancellationToken)
        {
            IReadOnlyList<InboundQueueMessage> pendentes =
                [.. Recebidas.Where(m => !Deletados.Contains(m.Id)).Take(maxMessages)];
            return Task.FromResult(pendentes);
        }

        public Task DeleteAsync(string id, string popReceipt, CancellationToken cancellationToken)
        {
            Deletados.Add(id);
            return Task.CompletedTask;
        }

        public Task AbandonAsync(string id, string popReceipt, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("abandon não deveria existir num turno verde");
        }
    }

    [Fact]
    public async Task FilaLigada_WebhookEnfileiraCru_EWorkerConsome_NaMeta()
    {
        var meta = new Mock<IMetaClient>();
        meta.Setup(m => m.SendTextAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var ai = new Mock<IAiCoachClient>();
        ai.Setup(c => c.LookupUserAsync("5541999998888", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LookupOutcome(123462, true, true));
        ai.Setup(c => c.SendMessageAsync(123462, "oi coach", It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .ReturnsAsync("Bom te ver! Qual foi o treino hoje?");

        var transport = new FakeTransport();
        var client = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Queue:Enabled", "true");
            builder.UseSetting("Queue:ConnectionString", "fake-para-teste");
            builder.UseSetting("Queue:PollDelaySeconds", "1");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IInboundQueueTransport>(_ => transport);
                services.AddScoped<IAiCoachClient>(_ => ai.Object);
                services.AddScoped<IMetaClient>(_ => meta.Object);
            });
        }).CreateClient();

        // Porta: a Meta NÃO é chamada no ato — a mensagem segue CRUA para a fila.
        var response = await client.PostAsync("/webhook", new StringContent(Payload, Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        meta.Verify(m => m.SendTextAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // Envelope cru da MESMA mensagem, com o perfil — e o id não sumiu no caminho.
        transport.Recebidas.Should().ContainSingle("a porta enfileira antes de processar");
        var envelope = InboundEnvelopeCodec.TryDeserialize(transport.Recebidas[0].Body);
        envelope.Should().NotBeNull();
        envelope!.Message.Id.Should().Be("wamid.fila-1");
        envelope.Message.Text!.Body.Should().Be("oi coach");
        envelope.ProfileName.Should().Be("Eduardo");

        // Worker: consume até a mensagem sair da fila (poll de 1s; teto honesto).
        var consumida = false;
        for (var tentativa = 0; tentativa < 150; tentativa++)
        {
            if (transport.Deletados.Contains(transport.Recebidas[0].Id))
            {
                consumida = true;
                break;
            }

            await Task.Delay(100);
        }

        consumida.Should().BeTrue("o worker tem que consumir até sair da fila");
        meta.Verify(m => m.SendTextAsync("5541999998888", "Bom te ver! Qual foi o treino hoje?", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FilaLigada_PortaEnfileiraCruA_NaoTocaNaEsteiraNoAto()
    {
        var transport = new FakeTransport();
        var client = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Queue:Enabled", "true");
            builder.UseSetting("Queue:ConnectionString", "fake-para-teste");
            builder.UseSetting("Queue:PollDelaySeconds", "1");
            builder.ConfigureTestServices(services =>
                services.AddSingleton<IInboundQueueTransport>(_ => transport));
        }).CreateClient();

        // Porta (flag LIGADA): ack 200 e a mensagem crua na FILA — nenhum processamento
        // no ato (o transporte fake não tem consumidor real neste teste: o processamento
        // pelo worker já é provado nos testes acima; aqui é a porta do webhook).
        var response = await client.PostAsync("/webhook", new StringContent(Payload, Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);

        transport.Recebidas.Should().ContainSingle("enfileira antes de processar");
    }
}
