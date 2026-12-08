using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sociallis.Totem.Api.Data;
using Sociallis.Totem.Api.Security;

namespace Sociallis.Totem.Api.Payments;

public sealed record ReceiptSmsRequest(bool ConfirmarEnvio);

public sealed record ReceiptSmsStatus(string Status, DateTimeOffset AtualizadoEm);

public sealed class ReceiptSms(TotemDatabase database, HttpClient client, IConfiguration configuration, TimeProvider clock)
{
    public const string Schema = """
        CREATE TABLE receipt_sms (
            payment_id TEXT PRIMARY KEY REFERENCES payments(id),
            status TEXT NOT NULL CHECK (status IN ('enviando','aceito','rejeitado','indeterminado')),
            updated_at TEXT NOT NULL,
            provider_id TEXT
        );
        """;

    public static void MapEndpoints(WebApplication app)
    {
        var route = app.MapGroup("/api/v1/pagamentos/{pagamentoId:guid}/comprovante/sms")
            .RequireAuthorization(TotemPolicies.Kiosk).WithTags("Comprovantes");
        route.MapGet("", (Guid pagamentoId, ClaimsPrincipal user, HttpResponse response, ReceiptSms sms) =>
        {
            response.Headers.CacheControl = "no-store";
            return sms.Get(TotemIdentity.TerminalId(user), pagamentoId);
        }).ProducesProblem(404);
        route.MapPost("", async (Guid pagamentoId, ReceiptSmsRequest input, ClaimsPrincipal user, HttpResponse response, ReceiptSms sms) =>
        {
            response.Headers.CacheControl = "no-store";
            if (!input.ConfirmarEnvio)
                throw new ApiException(400, "envio_sms_nao_confirmado", "Confirme o envio deste comprovante por SMS.");
            return await sms.SendAsync(TotemIdentity.TerminalId(user), pagamentoId);
        }).ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).ProducesProblem(503);
    }

    public ReceiptSmsStatus Get(string terminal, Guid paymentId)
    {
        using var connection = database.Open();
        return ReadStatus(connection, null, terminal, paymentId)
            ?? throw new ApiException(404, "sms_nao_encontrado", "Envio de comprovante não encontrado.");
    }

    public async Task<ReceiptSmsStatus> SendAsync(string terminal, Guid paymentId)
    {
        var account = configuration["Sms:Twilio:AccountSid"];
        var token = configuration["Sms:Twilio:AuthToken"];
        var sender = configuration["Sms:Twilio:From"];
        if (!configuration.GetValue<bool>("Sms:Enabled") || account is not { Length: 34 }
            || !account.StartsWith("AC", StringComparison.Ordinal) || !account[2..].All(Uri.IsHexDigit)
            || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(sender))
            throw new ApiException(503, "sms_indisponivel", "O envio de SMS está indisponível.");

        string destination;
        string receipt;
        using (var connection = database.Open())
        using (var transaction = connection.BeginTransaction())
        {
            if (ReadStatus(connection, transaction, terminal, paymentId) is { } existing)
                return existing;

            using var read = Command(connection, transaction, """
                SELECT p.status, p.customer_receipt, d.celular
                FROM payments p JOIN donations d ON d.id = p.donation_id
                WHERE p.id = $id AND p.terminal_id = $terminal;
                """, paymentId, terminal);
            using (var row = read.ExecuteReader())
            {
                if (!row.Read())
                    throw new ApiException(404, "pagamento_nao_encontrado", "Pagamento não encontrado.");
                if (row.GetString(0) != PaymentStatus.Approved || row.IsDBNull(1))
                    throw new ApiException(409, "comprovante_indisponivel", "O pagamento ainda está sem comprovante de aprovação.");
                receipt = row.GetString(1);
                destination = $"+55{row.GetString(2)}";
            }

            if (receipt.Length > 1600)
                throw new ApiException(409, "comprovante_longo", "O comprovante excede o tamanho permitido para SMS.");

            using var reserve = Command(connection, transaction,
                "INSERT INTO receipt_sms (payment_id, status, updated_at) VALUES ($id, 'enviando', $date);", paymentId);
            reserve.Parameters.AddWithValue("$date", clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
            reserve.ExecuteNonQuery();
            transaction.Commit();
        }

        var (status, id) = await SendToProvider(account, token, sender, destination, receipt);
        var updated = clock.GetUtcNow();
        using var resultConnection = database.Open();
        using var complete = Command(resultConnection, null,
            "UPDATE receipt_sms SET status = $status, updated_at = $date, provider_id = $sid WHERE payment_id = $id;", paymentId);
        complete.Parameters.AddWithValue("$status", status);
        complete.Parameters.AddWithValue("$date", updated.ToString("O", CultureInfo.InvariantCulture));
        complete.Parameters.AddWithValue("$sid", (object?)id ?? DBNull.Value);
        complete.ExecuteNonQuery();
        return new(status, updated);
    }

    private async Task<(string Status, string? Id)> SendToProvider(string account, string token, string sender, string destination, string receipt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.twilio.com/2010-04-01/Accounts/{account}/Messages.json")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["From"] = sender, ["To"] = destination, ["Body"] = receipt })
        };
        request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{account}:{token}")));
        try
        {
            using var response = await client.SendAsync(request);
            if (!response.IsSuccessStatusCode)
                return ((int)response.StatusCode is >= 400 and < 500 && response.StatusCode != HttpStatusCode.RequestTimeout
                    ? "rejeitado" : "indeterminado", null);
            using var result = await response.Content.ReadFromJsonAsync<JsonDocument>();
            return result is not null && result.RootElement.TryGetProperty("sid", out var sid) && sid.ValueKind == JsonValueKind.String
                && sid.GetString() is { Length: > 0 and <= 64 } messageId
                ? ("aceito", messageId) : ("indeterminado", null);
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            return ("indeterminado", null);
        }
    }

    private ReceiptSmsStatus? ReadStatus(SqliteConnection connection, SqliteTransaction? transaction, string terminal, Guid id)
    {
        using var command = Command(connection, transaction, """
            SELECT s.status, s.updated_at FROM receipt_sms s JOIN payments p ON p.id = s.payment_id
            WHERE s.payment_id = $id AND p.terminal_id = $terminal;
            """, id, terminal);
        using var row = command.ExecuteReader();
        if (!row.Read())
            return null;
        var status = row.GetString(0);
        var updated = DateTimeOffset.ParseExact(row.GetString(1), "O", CultureInfo.InvariantCulture);
        if (status == "enviando" && clock.GetUtcNow() - updated > TimeSpan.FromSeconds(30))
            status = "indeterminado";
        return new(status, updated);
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        Guid id, string? terminal = null)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        if (terminal is not null)
            command.Parameters.AddWithValue("$terminal", terminal);
        return command;
    }
}
