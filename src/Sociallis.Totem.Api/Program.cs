using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using Microsoft.OpenApi;
using Sociallis.Totem.Api;
using Sociallis.Totem.Api.Content;
using Sociallis.Totem.Api.Data;
using Sociallis.Totem.Api.Legacy;
using Sociallis.Totem.Api.Payments;
using Sociallis.Totem.Api.Security;
using Sociallis.Totem.Api.Shop;
using Sociallis.Totem.Api.Terminals;

var builder = WebApplication.CreateBuilder(args);
var developmentDemo = builder.Environment.IsDevelopment()
    && builder.Configuration.GetValue<bool>("DevelopmentDemo:Enabled");
var credentials = new TotemCredentials(builder.Configuration, developmentDemo);
var shopAuthentication = new ShopAuthentication(builder.Configuration, developmentDemo);
if (builder.Environment.IsProduction() && !credentials.HasRole(TotemPolicies.Admin))
    throw new InvalidOperationException("Configure uma credencial administrativa em Access:Keys antes de iniciar a API.");

var databasePath = builder.Configuration["Database:Path"] ?? "data/totem.db";
var database = new TotemDatabase(Path.GetFullPath(databasePath, builder.Environment.ContentRootPath));
builder.Services.AddSingleton(database);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TerminalDirectory>();
builder.Services.AddTotemContent();
builder.Services.AddSingleton<PaymentStore>();
builder.Services.AddHttpClient<ReceiptSms>(client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<ShopOrders>();
builder.Services.AddOptions<PaymentOptions>().BindConfiguration("Payments")
    .Validate(options => options.TempoLimiteSegundos is >= 15 and <= 3600)
    .Validate(options => !string.IsNullOrWhiteSpace(options.FusoHorario)
        && TimeZoneInfo.TryFindSystemTimeZoneById(options.FusoHorario, out _), "Configure um fuso horário válido em Payments:FusoHorario.")
    .ValidateOnStart();

builder.Services.AddSingleton(credentials);
builder.Services.AddSingleton(shopAuthentication);
builder.Services.AddAuthentication(TotemAuthentication.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, TotemAuthentication>(TotemAuthentication.SchemeName, _ => { })
    .AddJwtBearer(ShopAuthentication.Scheme, shopAuthentication.ConfigureJwt);
builder.Services.AddAuthorization(options =>
{
    foreach (var role in new[] { TotemPolicies.Admin, TotemPolicies.Terminal, TotemPolicies.Bridge, TotemPolicies.Integration })
        options.AddPolicy(role, policy => policy.RequireAuthenticatedUser().RequireRole(role));
    options.AddPolicy(TotemPolicies.Shop, policy => policy.AddAuthenticationSchemes(ShopAuthentication.Scheme)
        .RequireAuthenticatedUser().RequireRole(TotemPolicies.Shop));
    options.AddPolicy(TotemPolicies.Kiosk, policy => policy.AddAuthenticationSchemes(TotemAuthentication.SchemeName, ShopAuthentication.Scheme)
        .RequireAuthenticatedUser().RequireRole(TotemPolicies.Terminal, TotemPolicies.Shop));
});
builder.Services.AddRateLimiter(ShopAuthentication.ConfigureRateLimit);

var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("Location")));
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    var knownProxy = builder.Configuration["ReverseProxy:KnownProxy"];
    if (!string.IsNullOrWhiteSpace(knownProxy))
        options.KnownProxies.Add(System.Net.IPAddress.Parse(knownProxy));
});

builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
    context.ProblemDetails.Extensions["traceId"] = context.HttpContext.TraceIdentifier);
builder.Services.AddExceptionHandler<TotemExceptionHandler>();
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "Sociallis Totem Backend";
        document.Info.Version = "1.0";
        document.Info.Description = "API do totem de doações, administração de conteúdo e integração TEF.";
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
        {
            ["ShopJwt"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT",
                Description = "Token emitido pelo POST /auth."
            },
            ["TotemBearer"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http, Scheme = "bearer",
                Description = "Credencial do terminal, administrador, integração legada ou ponte TEF."
            }
        };
        return Task.CompletedTask;
    });
    options.AddOperationTransformer((operation, context, _) =>
    {
        var metadata = context.Description.ActionDescriptor.EndpointMetadata;
        if (metadata.OfType<IAllowAnonymous>().Any() || metadata.OfType<IAuthorizeData>().FirstOrDefault() is not { } auth)
            return Task.CompletedTask;

        var schemes = auth.Policy switch
        {
            TotemPolicies.Shop => new[] { "ShopJwt" },
            TotemPolicies.Kiosk => ["TotemBearer", "ShopJwt"],
            _ => ["TotemBearer"]
        };
        operation.Security = schemes.Select(scheme => new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference(scheme, context.Document)] = []
        }).ToList();
        return Task.CompletedTask;
    });
});
builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("sqlite", tags: ["ready"]);

var app = builder.Build();
database.Initialize(TerminalDirectory.Schema, ContentEndpoints.Schema, PaymentStore.Schema, LegacyEndpoints.Schema,
    ShopOrders.Schema, ReceiptSms.Schema);
if (developmentDemo)
    app.Services.GetRequiredService<TerminalDirectory>().SeedDemo();

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages(async context =>
{
    var status = context.HttpContext.Response.StatusCode;
    var (code, message) = status switch
    {
        400 => ("invalid_request", "Requisição inválida."),
        401 => ("unauthenticated", "Credencial ausente ou inválida."),
        403 => ("forbidden", "Credencial sem acesso a este recurso."),
        404 => ("not_found", "Recurso não encontrado."),
        405 => ("method_not_allowed", "Método HTTP indisponível para este recurso."),
        413 => ("payload_too_large", "O corpo excede o tamanho permitido."),
        415 => ("unsupported_media_type", "Tipo de conteúdo incompatível."),
        429 => ("too_many_requests", "Muitas tentativas. Aguarde antes de tentar novamente."),
        _ => ("http_error", "Não foi possível processar a requisição.")
    };
    await Results.Problem(statusCode: status, title: message,
        extensions: new Dictionary<string, object?> { ["code"] = code }).ExecuteAsync(context.HttpContext);
});
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapOpenApi().ExcludeFromDescription();
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new() { Predicate = check => check.Tags.Contains("ready") });
app.MapContentEndpoints();
app.MapTerminalEndpoints();
app.MapDonationEndpoints();
app.MapLegacyEndpoints();
app.MapPaymentBridgeEndpoints();
ReceiptSms.MapEndpoints(app);
ShopAuthentication.MapEndpoint(app);
app.MapShopEndpoints();

app.Run();

public partial class Program;

internal sealed class TotemExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        var (status, code, message) = exception switch
        {
            ApiException error => (error.StatusCode, error.Code, error.Message),
            BadHttpRequestException error => (error.StatusCode, "invalid_request", "Requisição inválida."),
            SqliteException { SqliteErrorCode: 5 or 6 } => (503, "database_busy", "Banco ocupado. Tente novamente."),
            _ => (500, "internal_error", "Erro interno ao processar a requisição.")
        };

        if (status == 500)
            return false;
        if (status == 503)
            context.Response.Headers.RetryAfter = "1";

        await Results.Problem(statusCode: status, title: message,
            extensions: new Dictionary<string, object?> { ["code"] = code }).ExecuteAsync(context);
        return true;
    }
}
