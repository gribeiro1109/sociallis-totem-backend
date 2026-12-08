using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sociallis.Totem.Api.Data;
using Sociallis.Totem.Api.Payments;
using Sociallis.Totem.Api.Security;

namespace Sociallis.Totem.Api.Tests;

public sealed class DonationApiTests
{
    private const string TerminalToken = "demo-terminal-sociallis-token-local";
    private const string BridgeToken = "demo-bridge-sociallis-token-local";
    private const string LegacyToken = "demo-integration-sociallis-token-local";

    [Fact]
    public async Task PixApprovalRequiresAnAuthenticatedBridgeAndReturnsThePersistedReceipt()
    {
        await using var factory = new TotemApiFactory();
        using var terminal = CreateClient(factory, TerminalToken);
        using var bridge = CreateClient(factory, BridgeToken);
        using var otherTerminal = CreateClient(factory, "test-second-terminal-sociallis-token");
        var input = new CreateDonationRequest("Pessoa de teste", "529.982.247-25", "(91) 90000-0000", false, 15.29m);

        using var malformed = await PostWithKey(terminal, "/api/v1/doacoes", input with { Cpf = "abcdefghijk" }, "invalid-1");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        using var created = await PostWithKey(terminal, "/api/v1/doacoes", input, "donation-1");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var donation = (await created.Content.ReadFromJsonAsync<DonationView>())!;
        Assert.Equal(15.29m, donation.Valor);
        Assert.Equal(1, donation.OrigemDoacao);
        Assert.Equal("aguardando_pagamento", donation.Status);
        Assert.DoesNotContain("cpf", await created.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        using var replay = await PostWithKey(terminal, "/api/v1/doacoes", input, "donation-1");
        Assert.Equal(donation.Id, (await replay.Content.ReadFromJsonAsync<DonationView>())?.Id);
        using var diverging = await PostWithKey(terminal, "/api/v1/doacoes", input with { Valor = 15.30m }, "donation-1");
        Assert.Equal(HttpStatusCode.Conflict, diverging.StatusCode);

        using var started = await PostWithKey(terminal, $"/api/v1/doacoes/{donation.Id}/pagamentos", new { formaPagamento = "pix" }, "attempt-1");
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var payment = (await started.Content.ReadFromJsonAsync<PaymentView>())!;
        Assert.Equal(PaymentStatus.Waiting, payment.Status);
        var paymentPath = $"/api/v1/pagamentos/{payment.Id}";
        using var forbiddenRead = await otherTerminal.GetAsync(paymentPath);
        Assert.Equal(HttpStatusCode.NotFound, forbiddenRead.StatusCode);
        var bridgePath = $"/api/v1/tef/pagamentos/{payment.Id}";

        using var forbidden = await terminal.PostAsJsonAsync($"{bridgePath}/assumir", new { operacaoId = "op-1" });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var claim = await bridge.PostAsJsonAsync($"{bridgePath}/assumir", new { operacaoId = "op-1" });
        claim.EnsureSuccessStatusCode();
        var job = (await claim.Content.ReadFromJsonAsync<PaymentJob>())!;
        Assert.Equal(122, job.FuncaoSitef);
        Assert.Equal("15,29", job.ValorSitef);

        using var qr = await bridge.PostAsJsonAsync($"{bridgePath}/eventos", new
        {
            operacaoId = "op-1", eventoId = "qr-1", status = PaymentStatus.Processing, qrCode = "QR-SIMULADO"
        });
        qr.EnsureSuccessStatusCode();
        var seen = await terminal.GetFromJsonAsync<PaymentView>(paymentPath);
        Assert.Equal("QR-SIMULADO", seen?.QrCode);

        using var approved = await bridge.PostAsJsonAsync($"{bridgePath}/eventos", new
        {
            operacaoId = "op-1", eventoId = "approval-1", status = PaymentStatus.Approved,
            nsu = "simulado-1", comprovanteCliente = "Comprovante simulado"
        });
        approved.EnsureSuccessStatusCode();
        var paid = await terminal.GetFromJsonAsync<DonationView>($"/api/v1/doacoes/{donation.Id}");
        Assert.Equal(PaymentStatus.Approved, paid?.Pagamento?.Status);
        Assert.Null(paid?.Pagamento?.QrCode);
        Assert.Equal("Comprovante simulado", paid?.Pagamento?.ComprovanteCliente);

        var smsPath = $"{paymentPath}/comprovante/sms";
        using var consentRequired = await terminal.PostAsJsonAsync(smsPath, new { confirmarEnvio = false });
        Assert.Equal(HttpStatusCode.BadRequest, consentRequired.StatusCode);
        using var disabled = await terminal.PostAsJsonAsync(smsPath, new { confirmarEnvio = true });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, disabled.StatusCode);

        using var fakeProvider = new FakeSmsProvider();
        using var smsClient = new HttpClient(fakeProvider);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sms:Enabled"] = "true",
            ["Sms:Twilio:AccountSid"] = $"AC{new string('0', 32)}",
            ["Sms:Twilio:AuthToken"] = "nao-e-uma-credencial-real",
            ["Sms:Twilio:From"] = "+5500000000000"
        }).Build();
        var sms = new ReceiptSms(factory.Services.GetRequiredService<TotemDatabase>(), smsClient, config, TimeProvider.System);
        var accepted = await sms.SendAsync("demo", payment.Id);
        Assert.Equal("aceito", accepted.Status);
        Assert.Equal(accepted, await sms.SendAsync("demo", payment.Id));
        Assert.Equal(1, fakeProvider.Count);
        Assert.Contains("To=+5591900000000", fakeProvider.Form);
        Assert.Contains("Body=Comprovante simulado", fakeProvider.Form);
    }

    [Fact]
    public async Task LegacyPersonIdCanBePassedVerbatimToRegisterAnIntent()
    {
        await using var factory = new TotemApiFactory();
        using var client = CreateClient(factory, LegacyToken);
        using var registered = await client.PostAsJsonAsync("/totemApi/Pessoa/InserirPessoa", new
        {
            nome = "Pessoa de teste", cpfcnpj = "529.982.247-25", numero_Telefone = "91900000000",
            aceita_Receber_Comunicacao = false, entidade = "1"
        });
        registered.EnsureSuccessStatusCode();
        var personId = await registered.Content.ReadAsStringAsync();
        Assert.True(long.TryParse(personId, out _));
        Assert.Equal("text/plain", registered.Content.Headers.ContentType?.MediaType);
        var body = new { valor = "10,25", data_Doacao = "2026-12-08T12:00:00.000Z", origem_Doacao = 1, id_Pessoa = personId, id_entidade = "1" };

        using var donation = await client.PostAsJsonAsync("/totemApi/Doacao/InserirDoacao", body);
        donation.EnsureSuccessStatusCode();
        var original = (await donation.Content.ReadFromJsonAsync<DonationView>())!;
        Assert.Equal(10.25m, original.Valor);
        Assert.Null(original.Pagamento);
        using var retry = await client.PostAsJsonAsync("/totemApi/Doacao/InserirDoacao", body);
        retry.EnsureSuccessStatusCode();
        Assert.Equal(original.Id, (await retry.Content.ReadFromJsonAsync<DonationView>())?.Id);
    }

    [Fact]
    public async Task ShopJwtCannotActAsBridgeAndOpenApiDescribesTheCredentials()
    {
        await using var factory = new TotemApiFactory();
        using var publicClient = factory.CreateClient();
        using var invalid = await publicClient.PostAsJsonAsync("/auth", new { idPartner = "demo-shop", secret = "incorreto" });
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);

        using var issued = await publicClient.PostAsJsonAsync("/auth", new { idPartner = "demo-shop", secret = "demo-shop-sociallis-secret-local" });
        issued.EnsureSuccessStatusCode();
        var token = (await issued.Content.ReadFromJsonAsync<ShopAuthResponse>())!;
        Assert.Equal("Bearer", token.TokenType);
        Assert.Equal(3, token.Token.Split('.').Length);
        Assert.Equal("no-store", issued.Headers.CacheControl?.ToString());

        using var shop = CreateClient(factory, token.Token);
        using var denied = await shop.GetAsync("/api/v1/tef/pagamentos/ativo");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var schema = await publicClient.GetFromJsonAsync<JsonDocument>("/openapi/v1.json");
        Assert.NotNull(schema);
        var schemes = schema.RootElement.GetProperty("components").GetProperty("securitySchemes");
        Assert.Equal("JWT", schemes.GetProperty("ShopJwt").GetProperty("bearerFormat").GetString());
        var paymentGet = schema.RootElement.GetProperty("paths").GetProperty("/api/v1/pagamentos/{pagamentoId}").GetProperty("get");
        Assert.True(paymentGet.GetProperty("security")[0].TryGetProperty("TotemBearer", out _));
    }

    internal static HttpClient CreateClient(TotemApiFactory factory, string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<HttpResponseMessage> PostWithKey<T>(HttpClient client, string path, T body, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private sealed class FakeSmsProvider : HttpMessageHandler
    {
        public int Count { get; private set; }
        public string Form { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            Form = WebUtility.UrlDecode(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = JsonContent.Create(new { sid = "SM-simulado" }) };
        }
    }
}
