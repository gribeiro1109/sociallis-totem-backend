using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Sociallis.Totem.Api.Terminals;

namespace Sociallis.Totem.Api.Security;

public sealed record ShopAuthRequest(string? IdPartner, string? Secret);

public sealed record ShopAuthResponse(
    string Token,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("token_type")] string TokenType);

public sealed class ShopAuthentication
{
    public const string Scheme = "ShopJwt";
    public const string RateLimit = "shop-auth";
    private const string Issuer = "sociallis-totem";
    private const string Audience = "sociallis-totem-shop";
    private static readonly byte[] UnknownPartnerHash = SHA256.HashData("unregistered-partner"u8);

    private readonly SymmetricSecurityKey key;
    private readonly int lifetimeSeconds;
    private readonly Dictionary<string, Partner> partners = new(StringComparer.Ordinal);

    public ShopAuthentication(IConfiguration configuration, bool developmentDemo)
    {
        lifetimeSeconds = configuration.GetValue("Shop:TokenLifetimeSeconds", 900);
        if (lifetimeSeconds is < 60 or > 3600)
            throw new InvalidOperationException("Shop:TokenLifetimeSeconds deve estar entre 60 e 3600.");

        foreach (var section in configuration.GetSection("Shop:Partners").GetChildren())
            AddPartner(section.Key, section["Secret"], section["TerminalId"], section["StoreCode"]);

        if (developmentDemo)
            AddPartner("demo-shop", "demo-shop-sociallis-secret-local", "demo", "1");

        if (partners.Values.GroupBy(partner => partner.TerminalId, StringComparer.Ordinal)
            .Any(group => group.Select(partner => partner.StoreCode).Distinct(StringComparer.Ordinal).Skip(1).Any()))
            throw new InvalidOperationException("Configure um único StoreCode Shop por terminal.");

        var configuredKey = configuration["Shop:SigningKey"];
        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            if (partners.Count > 0 && (!developmentDemo || partners.Count > 1))
                throw new InvalidOperationException("Configure Shop:SigningKey para os parceiros Shop.");

            key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
            return;
        }

        var decoded = new byte[128];
        if (!Convert.TryFromBase64String(configuredKey, decoded, out var length) || length < 32)
            throw new InvalidOperationException("Shop:SigningKey deve ser uma chave em Base64 de pelo menos 32 bytes.");
        key = new SymmetricSecurityKey(decoded[..length]);
    }

    public void ConfigureJwt(JwtBearerOptions options)
    {
        options.MapInboundClaims = false;
        options.IncludeErrorDetails = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = Issuer,
            ValidAudience = Audience,
            IssuerSigningKey = key,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            RoleClaimType = "role",
            NameClaimType = JwtRegisteredClaimNames.Sub,
            ValidateIssuerSigningKey = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(10)
        };
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                var principal = context.Principal;
                var id = principal?.FindFirstValue(JwtRegisteredClaimNames.Sub) ?? string.Empty;
                if (principal is null || !partners.TryGetValue(id, out var partner)
                    || principal.FindFirstValue(TotemIdentity.TerminalClaim) != partner.TerminalId
                    || principal.FindFirstValue(TotemIdentity.StoreCodeClaim) != partner.StoreCode
                    || context.HttpContext.RequestServices.GetRequiredService<TerminalDirectory>().FindActive(partner.TerminalId) is null)
                    context.Fail("Vínculo do parceiro inválido.");
                return Task.CompletedTask;
            }
        };
    }

    public ShopAuthResponse Issue(ShopAuthRequest request, TerminalDirectory terminals, TimeProvider clock)
    {
        var candidate = request.Secret is { Length: >= 24 and <= 512 } secret ? Hash(secret) : UnknownPartnerHash;
        partners.TryGetValue(request.IdPartner ?? string.Empty, out var partner);
        var valid = CryptographicOperations.FixedTimeEquals(candidate, partner?.Hash ?? UnknownPartnerHash);
        if (!valid || partner is null || terminals.FindActive(partner.TerminalId) is null)
            throw new ApiException(401, "partner_unauthorized", "Identificador ou segredo do parceiro inválido.");

        var now = clock.GetUtcNow().UtcDateTime;
        var claims = new Claim[]
        {
            new(JwtRegisteredClaimNames.Sub, request.IdPartner!),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new("role", TotemPolicies.Shop),
            new(TotemIdentity.TerminalClaim, partner.TerminalId),
            new(TotemIdentity.StoreCodeClaim, partner.StoreCode)
        };
        var token = new JwtSecurityToken(Issuer, Audience, claims, now, now.AddSeconds(lifetimeSeconds),
            new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new(new JwtSecurityTokenHandler().WriteToken(token), lifetimeSeconds, "Bearer");
    }

    public static void ConfigureRateLimit(RateLimiterOptions options)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.AddPolicy(RateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 12, Window = TimeSpan.FromMinutes(1) }));
    }

    public static void MapEndpoint(WebApplication app) => app.MapPost("/auth", IssueToken)
        .AllowAnonymous().RequireRateLimiting(RateLimit).WithTags("Shop / Autenticação")
        .WithSummary("Emite o JWT de integração para o parceiro Shop")
        .ProducesProblem(400).ProducesProblem(401).ProducesProblem(429);

    private static Ok<ShopAuthResponse> IssueToken(ShopAuthRequest request, ShopAuthentication auth,
        TerminalDirectory terminals, TimeProvider clock, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(auth.Issue(request, terminals, clock));
    }

    private void AddPartner(string id, string? secret, string? terminalId, string? storeCode)
    {
        if (id.Length > 128 || secret is not { Length: >= 24 and <= 512 } || secret.Any(char.IsWhiteSpace)
            || string.IsNullOrWhiteSpace(terminalId) || terminalId.Length > 64
            || string.IsNullOrWhiteSpace(storeCode) || storeCode.Length > 64
            || storeCode.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':'))
            || !partners.TryAdd(id, new(Hash(secret), terminalId, storeCode)))
            throw new InvalidOperationException($"Parceiro '{id}' inválido. Verifique Secret, TerminalId e StoreCode em Shop:Partners.");
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private sealed record Partner(byte[] Hash, string TerminalId, string StoreCode);
}
