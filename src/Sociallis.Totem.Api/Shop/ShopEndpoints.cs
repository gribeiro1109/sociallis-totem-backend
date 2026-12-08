using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Sociallis.Totem.Api.Security;
using Sociallis.Totem.Api.Terminals;

namespace Sociallis.Totem.Api.Shop;

public static class ShopEndpoints
{
    public static void MapShopEndpoints(this WebApplication app)
    {
        var shop = app.MapGroup("").RequireAuthorization(TotemPolicies.Shop).WithTags("Shop");
        shop.MapPost("/order", Create).WithName("ShopCriarPedido").WithSummary("Registra a doação como pedido Shop")
            .Produces<ShopOrderResult>().Produces<ShopOrderResult>(409).ProducesProblem(400);
        shop.MapGet("/sale-status-by-table-or-pad", Get).WithName("ShopConsultarPedido")
            .WithSummary("Consulta o pedido pela referência de exibição ou ID externo")
            .Produces<ShopSale>().ProducesProblem(400).ProducesProblem(404);
        shop.MapPut("/close-sale", Close).WithName("ShopFecharPedido")
            .WithSummary("Fecha um pedido com pagamento já confirmado")
            .Produces<ShopCloseResult>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409);
        shop.MapGet("/catalog", Catalog).WithName("ShopConsultarCatalogo").WithSummary("Lista a doação de valor livre");
        shop.MapPost("/fiscal-request", IResult (ShopFiscalRequest? _) => throw new ApiException(501, "integracao_fiscal_indisponivel",
                "O totem emite comprovante de pagamento. A integração opcional de NF-e está indisponível."))
            .WithName("ShopSolicitarNotaFiscal").WithSummary("Indica a disponibilidade da integração fiscal opcional")
            .ProducesProblem(501);
    }

    private static IResult Create(ShopOrderRequest request, ClaimsPrincipal user, HttpResponse response, ShopOrders orders)
    {
        response.Headers.CacheControl = "no-store";
        var result = orders.Create(TotemIdentity.TerminalId(user), TotemIdentity.StoreCode(user), request);
        return result.Conflict ? Results.Conflict(result) : Results.Ok(result);
    }

    private static ShopSale Get(string? table, [FromQuery(Name = "order_id")] string? orderId,
        ClaimsPrincipal user, HttpResponse response, ShopOrders orders)
    {
        response.Headers.CacheControl = "no-store";
        return orders.Get(TotemIdentity.TerminalId(user), TotemIdentity.StoreCode(user), orderId ?? table, exact: orderId is not null);
    }

    private static ShopCloseResult Close([FromQuery(Name = "order_id")] string? orderId,
        [FromQuery(Name = "cod_store")] string? store, ShopCloseRequest? request,
        ClaimsPrincipal user, HttpResponse response, ShopOrders orders)
    {
        response.Headers.CacheControl = "no-store";
        return orders.Close(TotemIdentity.TerminalId(user), TotemIdentity.StoreCode(user),
            Combine(store, request?.StoreCode), Combine(orderId, request?.OrderId));
    }

    private static ShopCatalogItem[] Catalog(ClaimsPrincipal user, TerminalDirectory terminals)
    {
        if (terminals.FindActive(TotemIdentity.TerminalId(user)) is null)
            throw new ApiException(404, "terminal_nao_encontrado", "Terminal ativo não encontrado.");
        return [new("PRATO", "Doações", "Único", 1, "Doação", 0m, ShopOrders.DonationCode, "Y", "other", true)];
    }

    private static string? Combine(string? query, string? body)
    {
        if (query is not null && body is not null && query != body)
            throw new ApiException(400, "parametros_divergentes", "Os parâmetros da consulta e do corpo devem ser iguais.");
        return query ?? body;
    }
}
