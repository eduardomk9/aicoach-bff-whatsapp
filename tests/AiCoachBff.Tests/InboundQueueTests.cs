using AiCoachBff.Api.Services;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace AiCoachBff.Tests;

/// <summary>
/// Fila durável (R25): o envelope versionado serializa de volta EXATAMENTE (é JSON na
/// fila — contrato estável entre versões do BFF); envelope venenoso morre na entrada;
/// worker: sucesso = DELETE, falha = ABANDON com retry (MaxDequeueCount) antes de PARK.
/// Tudo contra MOCK de IInboundQueueTransport — o transporte REAL contra Azurite é
/// opt-in (StorageQueueAzuriteTests) e nunca roda na suíte padrão.
/// </summary>
public sealed class InboundQueueTests
{
    private static InboundMessage TextMessage(string body = "oi coach", string id = "wamid.1", string from = "5541999998888") =>
        new(From: from, Id: id, Type: "text", Text: new InboundText(body));

    // ---------- envelope ----------

    [Fact]
    public void Envelope_RoundtripVoltaIdentico()
    {
        var original = new InboundEnvelope(
            InboundEnvelopeCodec.CurrentVersion,
            new(From: "5541999998888", Id: "wamid.abc", Type: "text", Text: new InboundText("treino de hj — pé e cão")),
            ProfileName: "Eduardo");

        var body = InboundEnvelopeCodec.Serialize(original);
        var volta = InboundEnvelopeCodec.TryDeserialize(body);

        volta.Should().NotBeNull();
        volta!.Version.Should().Be(InboundEnvelopeCodec.CurrentVersion);
        volta.Message.Id.Should().Be("wamid.abc");
        volta.Message.From.Should().Be("5541999998888");
        volta.Message.Text!.Body.Should().Be("treino de hj — pé e cão");
        volta.Message.Type.Should().Be("text");
        volta.ProfileName.Should().Be("Eduardo");
    }

    [Fact]
    public void Envelope_MidiaRoundtrip_CaptionIntacta()
    {
        var original = new InboundEnvelope(
            InboundEnvelopeCodec.CurrentVersion,
            new(From: "5541999998888", Id: "wamid.img", Type: "image", Text: null!,
                Image: new InboundMedia("media-1", "image/jpeg", "foto do treino")),
            ProfileName: null);

        var volta = InboundEnvelopeCodec.TryDeserialize(InboundEnvelopeCodec.Serialize(original))!;

        volta.Message.Image!.Id.Should().Be("media-1");
        volta.Message.Image!.Caption.Should().Be("foto do treino");
        volta.ProfileName.Should().BeNull();
    }

    [Theory]
    [InlineData("nao-e-json")]
    [InlineData("{\"version\":1}")]
    [InlineData("{\"version\":9,\"message\":{\"from\":\"5541999998888\",\"id\":\"wamid.1\"}}")]
    [InlineData("{\"version\":1,\"message\":{\"from\":\"\",\"id\":\"wamid.1\"}}")]
    public void Envelope_PoisonOrNull_VemNulo(string body)
    {
        InboundEnvelopeCodec.TryDeserialize(body).Should().BeNull();
    }

    // ---------- worker ----------

    private sealed class FakeTransport(List<InboundQueueMessage> fila) : IInboundQueueTransport
    {
        public List<InboundQueueMessage> Entregues { get; } = [];
        public List<string> Deletados { get; } = [];
        public List<string> Abandonados { get; } = [];
        public IReadOnlyList<InboundQueueMessage> Fila => fila;
        public int FalhaNoSend { get; init; }

        public Task SendAsync(string body, CancellationToken cancellationToken)
        {
            if (FalhaNoSend > 0)
            {
                throw new InvalidOperationException("fila fora");
            }

            var id = $"msg-{fila.Count + 1}";
            var message = new InboundQueueMessage(id, "receipt-1", DequeueCount: 1, body);
            fila.Add(message);
            Entregues.Add(message);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<InboundQueueMessage>> ReceiveAsync(
            int maxMessages, TimeSpan visibility, CancellationToken cancellationToken)
        {
            IReadOnlyList<InboundQueueMessage> lote = [.. fila.Where(m => !Deletados.Contains(m.Id))];
            return Task.FromResult(lote);
        }

        public Task DeleteAsync(string id, string popReceipt, CancellationToken cancellationToken)
        {
            if (id == "delete-sombra")
            {
                throw new InvalidOperationException("fila fora no delete");
            }

            Deletados.Add(id);
            return Task.CompletedTask;
        }

        public Task AbandonAsync(string id, string popReceipt, CancellationToken cancellationToken)
        {
            if (id == "abandon-sombra")
            {
                throw new InvalidOperationException("fila fora no abandon");
            }

            Abandonados.Add(id);
            return Task.CompletedTask;
        }
    }

    private static IServiceScopeFactory ScopeFactory(WebhookService? service)
    {
        // Scope de verdade, com APENAS o WebhookService entregue (o resto não é
        // resolvido pelo worker) — ou uma EXCEÇÃO no resolve (o "processamento falha").
        var services = new ServiceCollection();
        if (service is null)
        {
            services.AddScoped<WebhookService>(_ => throw new InvalidOperationException("coach fora do ar"));
        }
        else
        {
            services.AddSingleton(service);
        }

        var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IServiceScopeFactory>();
    }

    private static WebhookService WebhookDeTexto(Mock<IMetaClient>? meta = null)
    {
        var ai = new Mock<IAiCoachClient>();
        ai.Setup(c => c.LookupUserAsync("5541999998888", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LookupOutcome(123462, true, true));
        ai.Setup(c => c.SendMessageAsync(123462, It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .ReturnsAsync("Resposta do coach.");
        meta ??= new Mock<IMetaClient>();
        return new WebhookService(
            new DedupeCache(100), new UserGate(), ai.Object, meta.Object,
            new BffOptions { OnboardingMessage = "onboarding", NonTextMessage = "nao-entendi", FallbackErrorMessage = "fallback" },
            new DemoOptions(), Mock.Of<ILogger<WebhookService>>());
    }

    [Fact]
    public async Task Worker_PoisonEnvelope_ParkImediatoSemProcessar()
    {
        var transport = new FakeTransport([new("msg-1", "r1", DequeueCount: 1, "{\"version\":1}")]);
        var worker = new InboundQueueWorker(
            transport, ScopeFactory(WebhookDeTexto()), new QueueOptions { QueueName = "q" }, Mock.Of<ILogger<InboundQueueWorker>>());

        await worker.ProcessAsync(transport.Fila[0], CancellationToken.None);

        transport.Deletados.Should().ContainSingle("veneno sai da fila de primeira");
        transport.Abandonados.Should().BeEmpty();
    }

    [Fact]
    public async Task Worker_Sucesso_ProcessaDeleta_NaMeta()
    {
        var meta = new Mock<IMetaClient>();
        var transport = new FakeTransport([]);
        var service = WebhookDeTexto(meta);
        var queue = new StorageInboundQueue(transport, Mock.Of<ILogger<StorageInboundQueue>>());
        await queue.EnqueueAsync(TextMessage(body: "oi coach", id: "wamid.n1"), "Eduardo", CancellationToken.None);
        var worker = new InboundQueueWorker(transport, ScopeFactory(service), new QueueOptions { QueueName = "q" }, Mock.Of<ILogger<InboundQueueWorker>>());

        await worker.ProcessAsync(transport.Entregues[0], CancellationToken.None);

        meta.Verify(m => m.SendTextAsync("5541999998888", "Resposta do coach.", It.IsAny<CancellationToken>()), Times.Once);
        transport.Deletados.Should().ContainSingle("processou = sai da fila");
        transport.Abandonados.Should().BeEmpty();
    }

    [Fact]
    public async Task Worker_Falha_AntesDoMaxDequeue_Abandona()
    {
        var transport = new FakeTransport([]);
        var queue = new StorageInboundQueue(transport, Mock.Of<ILogger<StorageInboundQueue>>());
        await queue.EnqueueAsync(TextMessage(), null, CancellationToken.None);
        var fail = transport.Entregues[0] with { DequeueCount = 1 };
        var worker = new InboundQueueWorker(
            transport, ScopeFactory(null), new QueueOptions { QueueName = "q", MaxDequeueCount = 5 },
            Mock.Of<ILogger<InboundQueueWorker>>());

        await worker.ProcessAsync(fail, CancellationToken.None);

        transport.Abandonados.Should().ContainSingle("falha com retry disponível = mensagem VOLTA");
        transport.Deletados.Should().BeEmpty();
    }

    [Fact]
    public async Task Worker_Falha_UltimaTentativa_Park()
    {
        var transport = new FakeTransport([]);
        var queue = new StorageInboundQueue(transport, Mock.Of<ILogger<StorageInboundQueue>>());
        await queue.EnqueueAsync(TextMessage(), null, CancellationToken.None);
        var ultima = transport.Entregues[0] with { DequeueCount = 5, PopReceipt = "receipt-5" };
        var worker = new InboundQueueWorker(
            transport, ScopeFactory(null), new QueueOptions { QueueName = "q", MaxDequeueCount = 5 },
            Mock.Of<ILogger<InboundQueueWorker>>());

        await worker.ProcessAsync(ultima, CancellationToken.None);

        transport.Deletados.Should().ContainSingle("esgotadas as tentativas = park");
        transport.Abandonados.Should().BeEmpty();
    }

    [Fact]
    public async Task StorageQueue_Enqueue_Falha_Propaga()
    {
        var transport = new FakeTransport([]) { FalhaNoSend = 1 };
        var queue = new StorageInboundQueue(transport, Mock.Of<ILogger<StorageInboundQueue>>());

        var enqueue = async () => await queue.EnqueueAsync(TextMessage(), null, CancellationToken.None);

        await enqueue.Should().ThrowAsync<InvalidOperationException>().WithMessage("fila fora");
    }
}
