using System.Net;
using System.Text;
using Microsoft.AspNetCore.TestHost;
using AiCoachBff.Api.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace AiCoachBff.Tests;

/// <summary>
/// POST /outbound/notify (R25): Bearer de config (vazio = canal 404 INEXISTENTE,
/// errado = 401); DRY-RUN (default, padrão R22) NUNCA toca na Meta; texto dentro da
/// janela e template fora (o CHAMADOR decide — com os dois, o texto vence); validação
/// canônica do payload dos jobs do Notifications.
/// </summary>
public sealed class OutboundNotifyTests(WebApplicationFactory<global::Program> factory)
    : IClassFixture<WebApplicationFactory<global::Program>>
{
    private const string Token = "bearer-outbound-do-teste";

    private static string Payload(
        int userId = 123462,
        string waId = "5541999998888",
        string? text = "Seu relatório saiu!",
        (string name, string language, string[]? parameters)? template = null,
        string? kind = "recovery")
    {
        var templatePart = template is { } t
            ? $", \"template\": {{ \"name\": \"{t.name}\", \"language\": \"{t.language}\"{(t.parameters is null ? string.Empty : $", \"params\": [\"{string.Join("\", \"", t.parameters)}\"]")} }}"
            : string.Empty;
        var kindPart = kind is null ? string.Empty : $", \"kind\": \"{kind}\"";
        var textPart = text is null ? string.Empty : $", \"text\": \"{text}\"";
        return $"{{ \"userId\": {userId}, \"waId\": \"{waId}\"{kindPart}{textPart}{templatePart} }}";
    }

    private static HttpClient Client(WebApplicationFactory<global::Program> source,
        Mock<IMetaClient>? meta = null, bool dryRunOff = false, string? token = Token)
    {
        return source.WithWebHostBuilder(builder =>
        {
            if (token is not null)
            {
                builder.UseSetting("Outbound:NotifyToken", token);
            }

            if (dryRunOff)
            {
                builder.UseSetting("Outbound:DryRun", "false");
            }

            if (meta is not null)
            {
                builder.ConfigureTestServices(services =>
                    services.AddScoped<IMetaClient>(_ => meta.Object));
            }
        }).CreateClient();
    }

    private static HttpRequestMessage Post(string raw, string? bearer)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/outbound/notify")
        {
            Content = new StringContent(raw, Encoding.UTF8, "application/json"),
        };
        if (bearer is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", bearer);
        }

        return request;
    }

    /// <summary>Teste do canal REAL com o MetaClient de verdade contra HTTP FAKE —
    /// prova o payload JSON do Graph (type=template, name/language/params text).</summary>
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? UltimoJson { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                UltimoJson = request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            }
            catch (NotSupportedException)
            {
                UltimoJson = null;
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            return Task.FromResult(response);
        }
    }

    // ---------- validação canônica ----------

    [Fact]
    public void Validate_PedidoSóTexto_DevolveNul()
    {
        OutboundNotifyValidator.Validate(new OutboundNotifyRequest(123462, "5541999998888", "recovery", "oi", null))
            .Should().BeNull();
    }

    [Fact]
    public void Validate_PedidoSóTemplate_DevolveNul()
    {
        OutboundNotifyValidator.Validate(new OutboundNotifyRequest(
            123462, "5541999998888", "recovery", Text: null,
            Template: new OutboundNotifyTemplate("relatorio_pronto", "pt_BR", ["Eduardo"])))
            .Should().BeNull();
    }

    [Theory]
    [InlineData(0, "5541999998888")]
    [InlineData(-5, "5541999998888")]
    [InlineData(123462, "5511")]
    [InlineData(123462, "55a1999998888")]
    public void Validate_UserIdOuWaIdVazios_Rejeita(int userId, string waId)
    {
        OutboundNotifyValidator.Validate(new OutboundNotifyRequest(userId, waId, null, "oi", null))
            .Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Validate_SemTextESemTemplate_Rejeita()
    {
        OutboundNotifyValidator.Validate(new OutboundNotifyRequest(123462, "5541999998888", "recovery", Text: null, Template: null))
            .Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Validate_TemplateSemNameOuLanguage_Rejeita()
    {
        OutboundNotifyValidator.Validate(new OutboundNotifyRequest(
            123462, "5541999998888", null, Text: null, Template: new OutboundNotifyTemplate("", "pt_BR", null)))
            .Should().NotBeNullOrEmpty();
        OutboundNotifyValidator.Validate(new OutboundNotifyRequest(
            123462, "5541999998888", null, Text: null, Template: new OutboundNotifyTemplate("relatorio_pronto", "", null)))
            .Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Validate_ParamVazioOuGigante_Rejeita()
    {
        OutboundNotifyValidator.Validate(new OutboundNotifyRequest(
            123462, "5541999998888", null, Text: null,
            Template: new OutboundNotifyTemplate("relatorio_pronto", "pt_BR", [new string('x', 1025)])))
            .Should().NotBeNullOrEmpty();
    }

    // ---------- canal real (Graph) ----------

    [Fact]
    public async Task CanalReal_TextoEnvia_PelaMeta()
    {
        var meta = new Mock<IMetaClient>();
        var channel = new MetaNotifyChannel(meta.Object);

        var result = await channel.DispatchAsync(
            new OutboundNotifyRequest(123462, "5541999998888", "recovery", "Relatório pronto!", null), CancellationToken.None);

        result.Mode.Should().Be("sent");
        result.Detail.Should().Be("text");
        meta.Verify(m => m.SendTextAsync("5541999998888", "Relatório pronto!", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CanalReal_TemplateEnvia_ComNameELanguageEParams()
    {
        var meta = new Mock<IMetaClient>();
        var channel = new MetaNotifyChannel(meta.Object);

        var result = await channel.DispatchAsync(
            new OutboundNotifyRequest(123462, "5541999998888", "recovery", Text: null,
                Template: new OutboundNotifyTemplate("relatorio_pronto", "pt_BR", ["Eduardo"])), CancellationToken.None);

        result.Mode.Should().Be("sent");
        result.Detail.Should().Contain("relatorio_pronto");
        meta.Verify(m => m.SendTemplateAsync(
            "5541999998888", "relatorio_pronto", "pt_BR",
            It.Is<string[]>(ps => ps.Length == 1 && ps[0] == "Eduardo"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CanalReal_TextoVenceTemplate()
    {
        var meta = new Mock<IMetaClient>();

        await new MetaNotifyChannel(meta.Object).DispatchAsync(
            new OutboundNotifyRequest(123462, "5541999998888", null, "texto na janela",
                Template: new OutboundNotifyTemplate("relatorio_pronto", "pt_BR", null)), CancellationToken.None);

        meta.Verify(m => m.SendTextAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        meta.Verify(m => m.SendTemplateAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string[]?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MetaClient_Template_PayloadDoGraphComBody()
    {
        var handler = new CapturingHandler();
        var meta = new MetaClient(
            new HttpClient(handler),
            new MetaOptions { ApiVersion = "v23.0", PhoneNumberId = "PNID", AccessToken = "token-de-teste" },
            Mock.Of<Microsoft.Extensions.Logging.ILogger<MetaClient>>());

        await meta.SendTemplateAsync("5541999998888", "relatorio_pronto", "pt_BR", ["Eduardo"], CancellationToken.None);

        handler.UltimoJson.Should().NotBeNull();
        handler.UltimoJson!.Replace(" ", string.Empty).Replace("\n", string.Empty).Should().BeEquivalentTo(
            "{\"messaging_product\":\"whatsapp\",\"to\":\"5541999998888\",\"type\":\"template\"," +
            "\"template\":{\"name\":\"relatorio_pronto\",\"language\":{\"code\":\"pt_BR\"}," +
            "\"components\":[{\"type\":\"body\",\"parameters\":[{\"type\":\"text\",\"text\":\"Eduardo\"}]}]}}");
    }

    // ---------- controller (HTTP de verdade, factory do app) ----------

    [Fact]
    public async Task Endpoint_SemTokenConfigurado_Inexistente()
    {
        var client = Client(factory, token: null);

        var response = await client.SendAsync(Post(Payload(), bearer: null));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Endpoint_BearerErradoOuCabecaVazia_401()
    {
        var client = Client(factory);

        (await client.SendAsync(Post(Payload(), bearer: null))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.SendAsync(Post(Payload(), bearer: "Bearer token-errado"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.SendAsync(Post(Payload(), bearer: "Basic xyz"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Endpoint_DryRun_200MasMetaNUNCAChamada()
    {
        var meta = new Mock<IMetaClient>();
        var client = Client(factory, meta: meta);

        var response = await client.SendAsync(Post(Payload(), bearer: $"Bearer {Token}"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("\"mode\":\"dry-run\"").And.Contain("\"status\":\"dispatched\"");
        meta.Verify(m => m.SendTextAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        meta.Verify(m => m.SendTemplateAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string[]?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Endpoint_FlagOff_TextoChegaNaMeta()
    {
        var meta = new Mock<IMetaClient>();
        meta.Setup(m => m.SendTextAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var client = Client(factory, meta: meta, dryRunOff: true);

        var response = await client.SendAsync(Post(Payload(text: "Seu relatório saiu!"), bearer: $"Bearer {Token}"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("\"mode\":\"sent\"").And.Contain("text");
        meta.Verify(m => m.SendTextAsync("5541999998888", "Seu relatório saiu!", It.IsAny<CancellationToken>()), Times.Once);
        meta.Verify(m => m.SendTemplateAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string[]?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Endpoint_FlagOff_TemplateVaiPelaMeta()
    {
        var meta = new Mock<IMetaClient>();
        meta.Setup(m => m.SendTemplateAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string[]?>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var client = Client(factory, meta: meta, dryRunOff: true);

        var response = await client.SendAsync(
            Post(Payload(text: null, template: ("relatorio_pronto", "pt_BR", new[] { "Eduardo", "02/12" })), bearer: $"Bearer {Token}"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        meta.Verify(m => m.SendTemplateAsync(
            "5541999998888", "relatorio_pronto", "pt_BR",
            It.Is<string[]>(ps => ps.Length == 2 && ps[0] == "Eduardo" && ps[1] == "02/12"),
            It.IsAny<CancellationToken>()), Times.Once);
        meta.Verify(m => m.SendTextAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Endpoint_PayloadInvalido_400AntesDoCanal()
    {
        var meta = new Mock<IMetaClient>();

        (await Client(factory, meta: meta)
            .SendAsync(Post(Payload(userId: 0), bearer: $"Bearer {Token}")))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        meta.Verify(m => m.SendTextAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Endpoint_PayloadNaoJson_400()
    {
        (await Client(factory)
            .SendAsync(Post("nao-e-json", bearer: $"Bearer {Token}")))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
