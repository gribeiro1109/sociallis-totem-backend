using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Sociallis.Totem.Api.Data;
using Sociallis.Totem.Api.Payments;
using Sociallis.Totem.Api.Terminals;
using Xunit;

namespace Sociallis.Totem.Api.Tests;

public sealed class PaymentStoreTests : IDisposable
{
    private const string TerminalId = "terminal-1";
    private const string OtherTerminalId = "terminal-2";
    private static readonly CreateDonationRequest Donation = new("Pessoa de teste", "123.456.789-09", "(91) 99999-9999", false, 12.34m);
    private static readonly StartPaymentRequest Pix = new("pix");
    private readonly string folder = Path.Combine(Path.GetTempPath(), "sociallis-payment-" + Guid.NewGuid().ToString("N"));
    private readonly TestClock clock = new();
    private readonly TotemDatabase database;
    private readonly TerminalDirectory terminals;
    private readonly PaymentStore store;

    public PaymentStoreTests()
    {
        database = new TotemDatabase(Path.Combine(folder, "test.db"));
        database.Initialize(TerminalDirectory.Schema, PaymentStore.Schema);
        terminals = new TerminalDirectory(database);
        terminals.SaveEntity(new Entity(17, "Entidade de teste", true));
        terminals.SaveTerminal(new Terminal(TerminalId, 17, "Pinpad 1", "localhost", "T0000001", "T0000001", "op", true));
        terminals.SaveTerminal(new Terminal(OtherTerminalId, 17, "Pinpad 2", "localhost", "T0000001", "T0000002", "op", true));
        store = new PaymentStore(database, terminals, clock, Options.Create(new PaymentOptions { TempoLimiteSegundos = 30 }));
    }

    [Fact]
    public async Task ConcurrentAttemptsReserveOneTerminal()
    {
        var first = store.CreateDonation(TerminalId, Donation, "doacao-a");
        var second = store.CreateDonation(TerminalId, Donation, "doacao-b");

        var results = await Task.WhenAll(
            Task.Run(() => TryStart(first.Id, "pagamento-a")),
            Task.Run(() => TryStart(second.Id, "pagamento-b")));

        Assert.Single(results, entry => entry is PaymentView { Status: PaymentStatus.Waiting });
        Assert.Single(results, entry => entry is ApiException { StatusCode: 409, Code: "terminal_ocupado" });
    }

    [Fact]
    public async Task ConcurrentRetryWithSameKeyReturnsOnePayment()
    {
        var donation = store.CreateDonation(TerminalId, Donation, "doacao");
        var results = await Task.WhenAll(
            Task.Run(() => store.StartPayment(TerminalId, donation.Id, Pix, "pagamento")),
            Task.Run(() => store.StartPayment(TerminalId, donation.Id, Pix, "pagamento")));

        Assert.Equal(results[0], results[1]);
        Assert.Equal(results[0], store.GetActivePayment(TerminalId));
        var conflict = Assert.Throws<ApiException>(() => store.StartPayment(TerminalId, donation.Id, new("credito"), "pagamento"));
        Assert.Equal("conflito_idempotencia", conflict.Code);
    }

    [Fact]
    public void QueueExpiryReleasesTerminalButUnknownPaymentRequiresReconciliation()
    {
        var donation = store.CreateDonation(TerminalId, Donation, "doacao");
        var first = store.StartPayment(TerminalId, donation.Id, Pix, "p1");
        clock.Advance(31);
        Assert.Equal(PaymentStatus.Expired, store.GetPayment(TerminalId, first.Id).Status);

        var second = store.StartPayment(TerminalId, donation.Id, Pix, "p2");
        clock.Advance(29);
        var claim = store.ClaimPayment(TerminalId, second.Id, new("op-2"));
        Assert.True(claim.NovaOperacao);
        Assert.Equal("12,34", claim.ValorSitef);
        Assert.Equal(122, claim.FuncaoSitef);
        Assert.Equal("20261208", claim.DataFiscal);
        Assert.Equal("090031", claim.HoraFiscal);

        clock.Advance(2);
        Assert.Equal(PaymentStatus.Processing, store.GetPayment(TerminalId, second.Id).Status);
        var pixPayload = Report("op-2", "qr", PaymentStatus.Processing) with { QrCode = "pix-copia-e-cola" };
        Assert.Equal("pix-copia-e-cola", store.ReportPayment(TerminalId, second.Id, pixPayload).QrCode);

        clock.Advance(29);
        var reconciling = store.GetPayment(TerminalId, second.Id);
        Assert.Equal(PaymentStatus.Reconciling, reconciling.Status);
        Assert.Null(reconciling.QrCode);
        Assert.Equal("terminal_ocupado", Assert.Throws<ApiException>(() => store.StartPayment(TerminalId, donation.Id, Pix, "p3")).Code);

        var cancelled = store.ReportPayment(TerminalId, second.Id, Report("op-2", "reconciliada", PaymentStatus.Cancelled));
        Assert.Equal(PaymentStatus.Cancelled, cancelled.Status);
        Assert.Equal(PaymentStatus.Waiting, store.StartPayment(TerminalId, donation.Id, Pix, "p3").Status);
    }

    [Fact]
    public void ClaimAndEventRetriesAreScopedAndApprovalIsFinal()
    {
        var donation = store.CreateDonation(TerminalId, Donation, "doacao");
        Assert.Equal(donation, store.CreateDonation(TerminalId, Donation with { Cpf = "12345678909", Celular = "91999999999" }, "doacao"));
        Assert.Equal("conflito_idempotencia", Assert.Throws<ApiException>(() =>
            store.CreateDonation(TerminalId, Donation with { Valor = 12.35m }, "doacao")).Code);

        var payment = store.StartPayment(TerminalId, donation.Id, new("crédito"), "p1");
        var approved = Report("op-1", "aprovou", PaymentStatus.Approved) with
        {
            Nsu = "1234", ReferenciaExterna = "autorizador-12", CodigoAutorizacao = "AUT12",
            ComprovanteCliente = "VIA CLIENTE", ComprovanteEstabelecimento = "VIA ESTABELECIMENTO"
        };
        Assert.Equal("operacao_divergente", Assert.Throws<ApiException>(() => store.ReportPayment(TerminalId, payment.Id, approved)).Code);
        Assert.Equal("pagamento_inexistente", Assert.Throws<ApiException>(() => store.ClaimPayment(OtherTerminalId, payment.Id, new("op-1"))).Code);

        var firstClaim = store.ClaimPayment(TerminalId, payment.Id, new("op-1"));
        Assert.Equal(3, firstClaim.FuncaoSitef);
        Assert.True(firstClaim.NovaOperacao);
        Assert.False(store.ClaimPayment(TerminalId, payment.Id, new("op-1")).NovaOperacao);
        Assert.Equal("pagamento_indisponivel", Assert.Throws<ApiException>(() => store.ClaimPayment(TerminalId, payment.Id, new("op-2"))).Code);
        Assert.Equal(PaymentStatus.CancelRequested, store.CancelPayment(TerminalId, payment.Id).Status);

        var result = store.ReportPayment(TerminalId, payment.Id, approved);
        Assert.Equal(PaymentStatus.Approved, result.Status);
        Assert.Equal(result, store.ReportPayment(TerminalId, payment.Id, approved));
        Assert.Equal("conflito_idempotencia", Assert.Throws<ApiException>(() =>
            store.ReportPayment(TerminalId, payment.Id, approved with { Nsu = "5678" })).Code);
        Assert.Equal("transicao_pagamento_invalida", Assert.Throws<ApiException>(() =>
            store.ReportPayment(TerminalId, payment.Id, approved with { EventoId = "diferente" })).Code);
        Assert.Equal("doacao_confirmada", Assert.Throws<ApiException>(() => store.StartPayment(TerminalId, donation.Id, Pix, "p2")).Code);
        Assert.Equal("confirmada", store.GetDonation(TerminalId, donation.Id).Status);

        var job = store.GetPaymentJob(TerminalId, payment.Id);
        Assert.Equal("VIA CLIENTE", job.Pagamento.ComprovanteCliente);
        Assert.Equal("VIA ESTABELECIMENTO", job.ComprovanteEstabelecimento);
        Assert.Equal("AUT12", job.CodigoAutorizacao);
    }

    [Fact]
    public void PhysicalPaymentLockSurvivesReconfiguringTheTerminal()
    {
        var donation = store.CreateDonation(TerminalId, Donation, "doacao-a");
        var payment = store.StartPayment(TerminalId, donation.Id, Pix, "p1");
        store.ClaimPayment(TerminalId, payment.Id, new("op-1"));
        var configured = terminals.Find(TerminalId)!;
        terminals.SaveTerminal(configured with { Active = false });
        terminals.SaveTerminal(configured with { Id = OtherTerminalId });

        var otherDonation = store.CreateDonation(OtherTerminalId, Donation, "doacao-b");
        Assert.Equal("sitef_ocupado", Assert.Throws<ApiException>(() => store.StartPayment(OtherTerminalId, otherDonation.Id, Pix, "p2")).Code);
        Assert.Equal(PaymentStatus.Cancelled, store.ReportPayment(TerminalId, payment.Id, Report("op-1", "desfeita", PaymentStatus.Cancelled)).Status);
        Assert.Equal(PaymentStatus.Waiting, store.StartPayment(OtherTerminalId, otherDonation.Id, Pix, "p2").Status);
    }

    public void Dispose()
    {
        using (var connection = database.Open())
            SqliteConnection.ClearPool(connection);
        Directory.Delete(folder, recursive: true);
    }

    private object TryStart(Guid donationId, string key)
    {
        try { return store.StartPayment(TerminalId, donationId, Pix, key); }
        catch (ApiException exception) { return exception; }
    }

    private static ReportPaymentRequest Report(string operation, string eventId, string status) =>
        new(operation, eventId, status, null, null, null, null, null, null);

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }
}
