using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Sociallis.Totem.Api.Payments;
using Sociallis.Totem.Api.Security;
using Sociallis.Totem.Api.Shop;

namespace Sociallis.Totem.Api.Tests;

public sealed class ShopApiTests
{
    [Fact]
    public async Task PartnerCanCreateQueryAndCloseAnOrderAfterSiTefConfirms()
    {
        await using var factory = new TotemApiFactory();
        using var client = factory.CreateClient();
        using var anonymousCatalog = await client.GetAsync("/catalog");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousCatalog.StatusCode);
        using var login = await client.PostAsJsonAsync("/auth", new { idPartner = "demo-shop", secret = "demo-shop-sociallis-secret-local" });
        login.EnsureSuccessStatusCode();
        var auth = (await login.Content.ReadFromJsonAsync<ShopAuthResponse>())!;

        using var shop = DonationApiTests.CreateClient(factory, auth.Token);
        using var bridge = DonationApiTests.CreateClient(factory, "demo-bridge-sociallis-token-local");
        using var catalog = await shop.GetFromJsonAsync<JsonDocument>("/catalog");
        var item = Assert.Single(catalog!.RootElement.EnumerateArray());
        Assert.Equal("DOACAO", item.GetProperty("codigo_saipos").GetString());
        Assert.True(item.GetProperty("variable_price").GetBoolean());

        var order = new ShopOrderRequest("shop-order-100", "pad-1", "1", DateTimeOffset.UtcNow, "Teste", 0, 5.50m,
            new("external-customer", "Pessoa de teste", "91900000000", "52998224725", false),
            new("TAKEOUT", false, null),
            [new("DOACAO", "Doação", 1, 5.50m, null, [])],
            [new("PARTNER_PAYMENT", 5.50m, 0, "pix", "ONLINE")]);

        using var differentStore = await shop.PostAsJsonAsync("/order", order with { StoreCode = "2" });
        Assert.Equal(HttpStatusCode.Forbidden, differentStore.StatusCode);
        using var response = await shop.PostAsJsonAsync("/order", order);
        response.EnsureSuccessStatusCode();
        var created = (await response.Content.ReadFromJsonAsync<ShopOrderResult>())!;
        Assert.False(created.Conflict);
        Assert.True(created.SaleNumber > 0);

        using var replay = await shop.PostAsJsonAsync("/order", order);
        Assert.Equal(created, await replay.Content.ReadFromJsonAsync<ShopOrderResult>());
        using var conflict = await shop.PostAsJsonAsync("/order", order with { Notes = "Mudança" });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(created with { Conflict = true }, await conflict.Content.ReadFromJsonAsync<ShopOrderResult>());

        var second = order with { OrderId = "shop-order-101", DisplayId = "pad-2" };
        using var busy = await shop.PostAsJsonAsync("/order", second);
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        using var absent = await shop.GetAsync("/sale-status-by-table-or-pad?table=pad-2");
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);

        var sale = (await shop.GetFromJsonAsync<ShopSale>("/sale-status-by-table-or-pad?table=pad-1"))!;
        Assert.Equal(created.SaleNumber, sale.SaleNumber);
        Assert.Equal(5.50m, sale.TotalValue);
        Assert.Equal(PaymentStatus.Waiting, sale.Payment?.Status);
        Assert.Empty(sale.PaymentsAlreadyMade);
        var native = await shop.GetFromJsonAsync<PaymentView>($"/api/v1/pagamentos/{sale.Payment!.Id}");
        Assert.Equal(sale.Payment.Id, native?.Id);

        var closePath = $"/close-sale?order_id={order.OrderId}&cod_store={order.StoreCode}";
        using var pending = await shop.PutAsync(closePath, content: null);
        Assert.Equal(HttpStatusCode.Conflict, pending.StatusCode);
        using var divergent = await shop.PutAsJsonAsync(closePath, new ShopCloseRequest("other", "1"));
        Assert.Equal(HttpStatusCode.BadRequest, divergent.StatusCode);

        var tef = $"/api/v1/tef/pagamentos/{sale.Payment!.Id}";
        using var assumed = await bridge.PostAsJsonAsync($"{tef}/assumir", new { operacaoId = "shop-op-1" });
        assumed.EnsureSuccessStatusCode();
        using var approved = await bridge.PostAsJsonAsync($"{tef}/eventos", new
        {
            operacaoId = "shop-op-1", eventoId = "confirmed", status = PaymentStatus.Approved, nsu = "nsu-shop-1"
        });
        approved.EnsureSuccessStatusCode();

        using var closed = await shop.PutAsJsonAsync("/close-sale", new ShopCloseRequest(order.OrderId, order.StoreCode));
        closed.EnsureSuccessStatusCode();
        var close = (await closed.Content.ReadFromJsonAsync<ShopCloseResult>())!;
        Assert.Equal("closed", close.Status);
        using var closeReplay = await shop.PutAsync(closePath, content: null);
        Assert.Equal(close, await closeReplay.Content.ReadFromJsonAsync<ShopCloseResult>());
        var paid = await shop.GetFromJsonAsync<ShopSale>($"/sale-status-by-table-or-pad?order_id={order.OrderId}");
        Assert.Equal(5.50m, Assert.Single(paid!.PaymentsAlreadyMade).Amount);
        Assert.Equal("closed", paid.Status);

        using var secondCreated = await shop.PostAsJsonAsync("/order", second);
        secondCreated.EnsureSuccessStatusCode();
        using var fiscal = await shop.PostAsJsonAsync("/fiscal-request", new { order_id = order.OrderId, cod_store = "1" });
        Assert.Equal(HttpStatusCode.NotImplemented, fiscal.StatusCode);
    }
}
