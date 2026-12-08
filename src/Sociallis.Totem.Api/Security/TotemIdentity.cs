using System.Security.Claims;

namespace Sociallis.Totem.Api.Security;

public static class TotemPolicies
{
    public const string Admin = "admin";
    public const string Terminal = "terminal";
    public const string Bridge = "bridge";
    public const string Integration = "integration";
    public const string Shop = "shop";
    public const string Kiosk = "kiosk";
}

public static class TotemIdentity
{
    public const string TerminalClaim = "terminal_id";
    public const string StoreCodeClaim = "shop_store_code";

    public static string TerminalId(ClaimsPrincipal principal) =>
        principal.FindFirstValue(TerminalClaim)
        ?? throw new ApiException(403, "terminal_required", "A credencial precisa estar vinculada a um terminal.");

    public static string StoreCode(ClaimsPrincipal principal) =>
        principal.FindFirstValue(StoreCodeClaim)
        ?? throw new ApiException(403, "store_required", "A credencial precisa estar vinculada a uma loja.");
}
