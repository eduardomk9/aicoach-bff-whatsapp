using AiCoachBff.Api.Services;
using Azure.Storage.Queues;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// Config por secção (defaults não sensíveis no appsettings.json; segredos por
// env / secretref nas Container Apps — Chave__Aninhada=secretref:<secret>).
builder.Services.Configure<MetaOptions>(builder.Configuration.GetSection(MetaOptions.Section));
builder.Services.Configure<AiCoachOptions>(builder.Configuration.GetSection(AiCoachOptions.Section));
builder.Services.Configure<BffOptions>(builder.Configuration.GetSection(BffOptions.Section));
builder.Services.Configure<DemoOptions>(builder.Configuration.GetSection(DemoOptions.Section));
builder.Services.Configure<QueueOptions>(builder.Configuration.GetSection(QueueOptions.Section));
builder.Services.Configure<OutboundOptions>(builder.Configuration.GetSection(OutboundOptions.Section));

// As options cruas para os construtores dos clients (o DI dos typed clients
// não injeta IOptions — injeta a classe).
builder.Services.AddSingleton<MetaOptions>(sp => sp.GetRequiredService<IOptions<MetaOptions>>().Value);
builder.Services.AddSingleton<AiCoachOptions>(sp => sp.GetRequiredService<IOptions<AiCoachOptions>>().Value);
builder.Services.AddSingleton<BffOptions>(sp => sp.GetRequiredService<IOptions<BffOptions>>().Value);
builder.Services.AddSingleton<DemoOptions>(sp => sp.GetRequiredService<IOptions<DemoOptions>>().Value);
builder.Services.AddSingleton<QueueOptions>(sp => sp.GetRequiredService<IOptions<QueueOptions>>().Value);
builder.Services.AddSingleton<OutboundOptions>(sp => sp.GetRequiredService<IOptions<OutboundOptions>>().Value);

builder.Services.AddControllers();

// HttpClient do Graph: timeout folgado para upload de mídia.
builder.Services.AddHttpClient<IMetaClient, MetaClient>("meta", (_, client) =>
{
    client.BaseAddress = new Uri("https://graph.facebook.com");
    client.Timeout = TimeSpan.FromSeconds(120);
});

// HttpClients da API: o de chat espera o LLM (bloqueante, pior caso ~3min) —
// timeout = MaxWaitSeconds + folga; o curto serve login/lookup/lead. O
// AiCoachClient fala com eles pelo nome (IHttpClientFactory no próprio client).
var maxWait = builder.Configuration.GetSection(BffOptions.Section).Get<BffOptions>()?.MaxWaitSeconds ?? 180;
builder.Services.AddHttpClient("aicoach", (_, client) =>
{
    client.BaseAddress = new Uri(builder.Configuration["AiCoach:BaseUrl"] ?? "http://localhost:5105");
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddHttpClient("aicoach-chat", (_, client) =>
{
    client.BaseAddress = new Uri(builder.Configuration["AiCoach:BaseUrl"] ?? "http://localhost:5105");
    client.Timeout = TimeSpan.FromSeconds(maxWait + 60);
});

builder.Services.AddSingleton(sp =>
{
    var options = builder.Configuration.GetSection(BffOptions.Section).Get<BffOptions>() ?? new BffOptions();
    return new DedupeCache(options.DedupeCacheSize);
});
// A fila por usuário é estado entre requests — SINGLETON (o WebhookService é scoped).
builder.Services.AddSingleton<UserGate>();
// Rajada do canal demo (janela fixa por IP) — estado entre requests, SINGLETON.
builder.Services.AddSingleton<DemoLimiter>();
builder.Services.AddScoped<IAiCoachClient, AiCoachClient>();
builder.Services.AddScoped<WebhookService>();

// R25 — fila durável do webhook (flag Queue:Enabled; default DESLIGADA = in-line igual
// ao R20). Ligada: a porta enfileira ANTES de processar (Storage Queue; Azurite em dev)
// e o worker consome com visibility-timeout, abandon com retry antes de park.
var queueOptions = builder.Configuration.GetSection(QueueOptions.Section).Get<QueueOptions>() ?? new QueueOptions();
if (queueOptions.Enabled && !string.IsNullOrWhiteSpace(queueOptions.ConnectionString))
{
    builder.Services.AddSingleton(_ => new QueueServiceClient(queueOptions.ConnectionString));
    builder.Services.AddSingleton<IInboundQueueTransport>(sp =>
        new StorageInboundQueueTransport(
            sp.GetRequiredService<QueueServiceClient>(),
            sp.GetRequiredService<QueueOptions>().QueueName));
    builder.Services.AddSingleton<IInboundQueue, StorageInboundQueue>();
    builder.Services.AddHostedService<InboundQueueWorker>();
}
else
{
    builder.Services.AddSingleton<IInboundQueue, InlineInboundQueue>();
}


// R25 — canal do /outbound/notify: DryRun (default, padrão R22) NUNCA fala com a Meta
// real; a troca é CONFIG (Outbound:DryRun=false), nunca código. SCOPED: o canal real
// fala IMetaClient, que é scoped (singleton resolveria scoped = validação do provider
// derruba o boot).
if ((builder.Configuration.GetSection(OutboundOptions.Section).Get<OutboundOptions>() ?? new OutboundOptions()).DryRun)
{
    builder.Services.AddScoped<IOutboundNotifyChannel, DryRunNotifyChannel>();
}
else
{
    builder.Services.AddScoped<IOutboundNotifyChannel, MetaNotifyChannel>();
}

var app = builder.Build();

// Fail-closed (régua da Nuvem): fora de Development, a Meta SEM os 4 valores mata o boot
// — env omitida/secretref mal-nomeada sobe o container sem falhar por si só, e o
// /healthz (sem dependências, de propósito) seguiria verde com a assinatura DESLIGADA.
// Os testes rodam em Development (WebApplicationFactory) — a suíte não estoura.
if (!app.Environment.IsDevelopment())
{
    var meta = app.Services.GetRequiredService<IOptions<MetaOptions>>().Value;
    if (string.IsNullOrWhiteSpace(meta.AppSecret)
        || string.IsNullOrWhiteSpace(meta.AccessToken)
        || string.IsNullOrWhiteSpace(meta.WebhookVerifyToken)
        || string.IsNullOrWhiteSpace(meta.PhoneNumberId))
    {
        throw new InvalidOperationException(
            "Config da Meta incompleta fora de Development (Meta:AppSecret/AccessToken/WebhookVerifyToken/PhoneNumberId vazios) — o webhook subiria SEM assinatura.");
    }

    var aiCoachOpts = app.Services.GetRequiredService<IOptions<AiCoachOptions>>().Value;
    if (string.IsNullOrWhiteSpace(aiCoachOpts.ServicePassword))
    {
        throw new InvalidOperationException("Config incompleta fora de Development (AiCoach:ServicePassword vazio) — o login SERVICE falharia em loop.");
    }

    // Chave do canal demo: se configurada, força mínima em Production (review R20).
    // Chave curta é enumerável; vazia segue fail-closed (canal nem existe) — só
    // rejeita chave FRACA configurada.
    // R25 fila duravel: ligada SEM connection string = a porta morre no enqueue e a
    // mensagem some (a Meta nao re-entrega 200) — fail-closed: nao sobe nem a meio.
    var queueOpts = app.Services.GetRequiredService<IOptions<QueueOptions>>().Value;
    if (queueOpts.Enabled && string.IsNullOrWhiteSpace(queueOpts.ConnectionString))
    {
        throw new InvalidOperationException("Queue:Enabled=true sem Queue:ConnectionString (Production) — o webhook enfileiraria e perderia a mensagem.");
    }

var demoOpts = app.Services.GetRequiredService<IOptions<DemoOptions>>().Value;
    if (!string.IsNullOrEmpty(demoOpts.AccessKey) && demoOpts.AccessKey.Length < 20)
    {
        throw new InvalidOperationException(
            "Demo:AccessKey configurada com menos de 20 caracteres em Production — chave fraca é enumerável. Gere uma chave longa aleatória ou deixe vazia (canal desligado).");
    }
}

// Probe de saúde (Container Apps + verificação de deploy): anônimo, sem dependências.
app.MapGet("/healthz", () => Results.Ok(new { status = "healthy" }));

// Front demo (R20): wwwroot/index.html na raiz (a página do canal web provisório —
// mesma origem do /demo, sem CORS e sem hospedagem apartada).
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapControllers();

app.Run();

public partial class Program;
