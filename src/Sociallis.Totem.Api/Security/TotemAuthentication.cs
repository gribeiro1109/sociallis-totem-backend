using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Sociallis.Totem.Api.Security;

public sealed record AccessKeyOptions(string? Token, string? Role, string? TerminalId);

public sealed class TotemCredentials
{
    private readonly List<Credential> credentials = [];

    public TotemCredentials(IConfiguration configuration, bool developmentDemo)
    {
        foreach (var section in configuration.GetSection("Access:Keys").GetChildren())
        {
            var options = section.Get<AccessKeyOptions>() ?? throw InvalidKey(section.Key);
            Add(section.Key, options);
        }

        if (developmentDemo)
        {
            Add("demo-admin", new("demo-admin-sociallis-token-local", TotemPolicies.Admin, null));
            Add("demo-terminal", new("demo-terminal-sociallis-token-local", TotemPolicies.Terminal, "demo"));
            Add("demo-bridge", new("demo-bridge-sociallis-token-local", TotemPolicies.Bridge, "demo"));
            Add("demo-integration", new("demo-integration-sociallis-token-local", TotemPolicies.Integration, "demo"));
        }
    }

    public bool HasRole(string role) => credentials.Any(credential => credential.Role == role);

    public (string Name, string Role, string? TerminalId)? Authenticate(string token)
    {
        if (token.Length is < 24 or > 512)
            return null;

        var hash = Hash(token);
        foreach (var credential in credentials)
        {
            if (CryptographicOperations.FixedTimeEquals(credential.Hash, hash))
                return (credential.Name, credential.Role, credential.TerminalId);
        }

        return null;
    }

    private void Add(string name, AccessKeyOptions options)
    {
        if (options.Token is not { Length: >= 24 and <= 512 } token || token.Any(char.IsWhiteSpace)
            || options.Role is not (TotemPolicies.Admin or TotemPolicies.Terminal or TotemPolicies.Bridge or TotemPolicies.Integration)
            || (options.Role != TotemPolicies.Admin && string.IsNullOrWhiteSpace(options.TerminalId)))
            throw InvalidKey(name);

        var hash = Hash(token);
        if (credentials.Any(credential => CryptographicOperations.FixedTimeEquals(credential.Hash, hash)))
            throw new InvalidOperationException("Cada credencial deve ter um token distinto.");

        credentials.Add(new(name, hash, options.Role, options.TerminalId));
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static InvalidOperationException InvalidKey(string name) =>
        new($"Credencial '{name}' inválida. Verifique Token, Role e TerminalId em Access:Keys.");

    private sealed record Credential(string Name, byte[] Hash, string Role, string? TerminalId);
}

public sealed class TotemAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    TotemCredentials credentials) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "TotemBearer";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out var header))
            return Task.FromResult(AuthenticateResult.NoResult());

        if (header.Count != 1 || !AuthenticationHeaderValue.TryParse(header[0], out var authorization)
            || !string.Equals(authorization.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || authorization.Parameter is not { } token || credentials.Authenticate(token) is not { } account)
            return Task.FromResult(AuthenticateResult.Fail("Credencial inválida."));

        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, account.Name), new(ClaimTypes.Role, account.Role) };
        if (account.TerminalId is not null)
            claims.Add(new(TotemIdentity.TerminalClaim, account.TerminalId));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        return base.HandleChallengeAsync(properties);
    }
}
