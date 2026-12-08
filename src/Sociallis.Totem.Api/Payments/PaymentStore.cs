using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Sociallis.Totem.Api.Data;
using Sociallis.Totem.Api.Terminals;

namespace Sociallis.Totem.Api.Payments;

public sealed class PaymentStore(
    TotemDatabase database,
    TerminalDirectory terminals,
    TimeProvider clock,
    IOptions<PaymentOptions> options)
{
    private const int TotemOrigin = 1;
    private const string Currency = "BRL";
    private const string ActiveStates = "'aguardando_terminal','em_processamento','cancelamento_solicitado','em_conciliacao'";

    public const string Schema = """
        CREATE TABLE IF NOT EXISTS donations (
            id TEXT PRIMARY KEY,
            terminal_id TEXT NOT NULL REFERENCES terminals(id),
            entity_id INTEGER NOT NULL REFERENCES entities(id),
            nome TEXT NOT NULL,
            cpf TEXT NOT NULL,
            celular TEXT NOT NULL,
            aceita_comunicacao INTEGER NOT NULL,
            valor_centavos INTEGER NOT NULL CHECK (valor_centavos > 0),
            created_at TEXT NOT NULL,
            idempotency_key TEXT NOT NULL,
            UNIQUE (terminal_id, idempotency_key)
        );

        CREATE TABLE IF NOT EXISTS payments (
            id TEXT PRIMARY KEY,
            donation_id TEXT NOT NULL REFERENCES donations(id),
            terminal_id TEXT NOT NULL REFERENCES terminals(id),
            method TEXT NOT NULL CHECK (method IN ('credito', 'debito', 'pix')),
            status TEXT NOT NULL CHECK (status IN ('aguardando_terminal','em_processamento','cancelamento_solicitado',
                                                   'em_conciliacao','aprovado','recusado','cancelado','expirado')),
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            deadline_at TEXT NOT NULL,
            voucher TEXT NOT NULL UNIQUE,
            fiscal_date TEXT NOT NULL,
            fiscal_time TEXT NOT NULL,
            sitef_host TEXT NOT NULL,
            sitef_store TEXT NOT NULL,
            sitef_terminal TEXT NOT NULL,
            sitef_operator TEXT NOT NULL,
            operation_id TEXT,
            nsu TEXT,
            authorization_code TEXT,
            external_reference TEXT,
            qr_code TEXT,
            customer_receipt TEXT,
            merchant_receipt TEXT,
            idempotency_key TEXT NOT NULL,
            UNIQUE (terminal_id, idempotency_key),
            UNIQUE (terminal_id, operation_id)
        );

        CREATE INDEX IF NOT EXISTS ix_payments_donation ON payments(donation_id);
        CREATE UNIQUE INDEX IF NOT EXISTS uq_payments_active_terminal ON payments(terminal_id)
            WHERE status IN ('aguardando_terminal','em_processamento','cancelamento_solicitado','em_conciliacao');
        CREATE UNIQUE INDEX IF NOT EXISTS uq_payments_active_sitef ON payments(
            sitef_host COLLATE NOCASE, sitef_store COLLATE NOCASE, sitef_terminal COLLATE NOCASE)
            WHERE status IN ('aguardando_terminal','em_processamento','cancelamento_solicitado','em_conciliacao');
        CREATE UNIQUE INDEX IF NOT EXISTS uq_payments_approved_donation ON payments(donation_id)
            WHERE status = 'aprovado';
        CREATE UNIQUE INDEX IF NOT EXISTS uq_payments_approved_reference ON payments(terminal_id, external_reference)
            WHERE status = 'aprovado' AND external_reference IS NOT NULL;

        CREATE TABLE IF NOT EXISTS payment_events (
            payment_id TEXT NOT NULL REFERENCES payments(id),
            event_id TEXT NOT NULL,
            payload_hash BLOB,
            status TEXT NOT NULL,
            received_at TEXT NOT NULL,
            PRIMARY KEY (payment_id, event_id)
        );
        """;

    public DonationView CreateDonation(string terminalId, CreateDonationRequest request, string idempotencyKey,
        int? expectedEntityId = null)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var donation = CreateDonation(transaction, terminalId, request, idempotencyKey, expectedEntityId);
        transaction.Commit();
        return donation;
    }

    public DonationView CreateDonation(SqliteTransaction transaction, string terminalId, CreateDonationRequest request,
        string idempotencyKey, int? expectedEntityId = null)
    {
        ValidateKey(idempotencyKey);
        var input = DonationInput.Normalize(request);

        var previous = ReadDonation(transaction, "idempotency_key = $key", idempotencyKey, terminalId);
        if (previous is not null)
        {
            EnsureExpectedEntity(previous.EntidadeId, expectedEntityId);
            if (previous.Input != input) throw IdempotencyConflict();
            Expire(transaction, terminalId, Now());
            return ToDonationView(transaction, previous);
        }

        var terminal = GetAvailableTerminal(transaction, terminalId);
        EnsureExpectedEntity(terminal.EntityId, expectedEntityId);
        var now = Now();
        var id = Guid.NewGuid();
        using var insert = Command(transaction, """
            INSERT INTO donations (id, terminal_id, entity_id, nome, cpf, celular, aceita_comunicacao,
                                   valor_centavos, created_at, idempotency_key)
            VALUES ($id, $terminal, $entity, $name, $cpf, $phone, $consent, $amount, $now, $key)
            """, ("id", Id(id)), ("terminal", terminalId), ("entity", terminal.EntityId), ("name", input.Nome),
            ("cpf", input.Cpf), ("phone", input.Celular), ("consent", input.AceitaComunicacao),
            ("amount", input.ValorCentavos), ("now", Timestamp(now)), ("key", idempotencyKey));
        insert.ExecuteNonQuery();
        return new DonationView(id, terminal.EntityId, input.ValorCentavos / 100m, Currency, TotemOrigin,
            "aguardando_pagamento", now, null);
    }

    public DonationView GetDonation(string terminalId, Guid donationId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var view = GetDonation(transaction, terminalId, donationId);
        transaction.Commit();
        return view;
    }

    public DonationView GetDonation(SqliteTransaction transaction, string terminalId, Guid donationId)
    {
        var donation = RequireDonation(transaction, terminalId, donationId);
        Expire(transaction, terminalId, Now());
        return ToDonationView(transaction, donation);
    }

    public PaymentView StartPayment(string terminalId, Guid donationId, StartPaymentRequest request, string idempotencyKey)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        try
        {
            var payment = StartPayment(transaction, terminalId, donationId, request, idempotencyKey);
            transaction.Commit();
            return payment;
        }
        catch (ApiException exception) when (exception.Code is "terminal_ocupado" or "sitef_ocupado")
        {
            transaction.Commit();
            throw;
        }
    }

    public PaymentView StartPayment(SqliteTransaction transaction, string terminalId, Guid donationId,
        StartPaymentRequest request, string idempotencyKey)
    {
        ValidateKey(idempotencyKey);
        var method = NormalizeMethod(request.FormaPagamento);
        var now = Now();
        Expire(transaction, terminalId, now);

        var previous = ReadPayment(transaction, "p.idempotency_key = $key", idempotencyKey, terminalId);
        if (previous is not null)
        {
            if (previous.View.DoacaoId != donationId || previous.View.FormaPagamento != method)
                throw IdempotencyConflict();
            return previous.View;
        }

        var donation = RequireDonation(transaction, terminalId, donationId);
        var terminal = GetAvailableTerminal(transaction, terminalId);
        if (terminal.EntityId != donation.EntidadeId)
            throw new ApiException(409, "entidade_alterada", "A entidade do terminal mudou desde a criação da doação.");
        if (terminal.SitefHost is null || terminal.SitefStore is null || terminal.SitefTerminal is null || terminal.SitefOperator is null)
            throw new ApiException(409, "terminal_sem_sitef", "O terminal está sem configuração SiTef.");

        if (ReadPayment(transaction, "p.donation_id = $key AND p.status = 'aprovado'", Id(donationId), terminalId) is not null)
            throw new ApiException(409, "doacao_confirmada", "A doação já tem um pagamento aprovado.");
        if (ReadPayment(transaction, $"p.status IN ({ActiveStates})", null, terminalId) is not null)
            throw new ApiException(409, "terminal_ocupado", "O terminal já tem um pagamento em andamento.");
        var sitefOwner = ActiveSitefOwner(transaction, terminal);
        if (sitefOwner is not null) Expire(transaction, sitefOwner, now);
        if (sitefOwner is not null && ActiveSitefOwner(transaction, terminal) is not null)
            throw new ApiException(409, "sitef_ocupado", "A identificação SiTef já tem um pagamento em andamento.");

        var id = Guid.NewGuid();
        var voucher = id.ToString("N")[..20];
        var deadline = now.AddSeconds(options.Value.TempoLimiteSegundos);
        var fiscalTime = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(options.Value.FusoHorario));
        using var insert = Command(transaction, """
            INSERT INTO payments (id, donation_id, terminal_id, method, status, created_at, updated_at, deadline_at,
                                  voucher, fiscal_date, fiscal_time, sitef_host, sitef_store, sitef_terminal, sitef_operator,
                                  idempotency_key)
            VALUES ($id, $donation, $terminal, $method, $status, $now, $now, $deadline, $voucher, $date, $time,
                    $host, $store, $sitef_terminal, $operator, $key)
            """, ("id", Id(id)), ("donation", Id(donationId)), ("terminal", terminalId), ("method", method),
            ("status", PaymentStatus.Waiting), ("now", Timestamp(now)), ("deadline", Timestamp(deadline)),
            ("voucher", voucher), ("date", fiscalTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture)),
            ("time", fiscalTime.ToString("HHmmss", CultureInfo.InvariantCulture)), ("host", terminal.SitefHost),
            ("store", terminal.SitefStore), ("sitef_terminal", terminal.SitefTerminal), ("operator", terminal.SitefOperator),
            ("key", idempotencyKey));
        insert.ExecuteNonQuery();
        LogEvent(transaction, id, "backend:criado", PaymentStatus.Waiting, now);
        return new PaymentView(id, donationId, method, PaymentStatus.Waiting, donation.Input.ValorCentavos / 100m,
            Currency, voucher, now, now, deadline, null, null, null, null);
    }

    public PaymentView GetPayment(string terminalId, Guid paymentId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var payment = GetPayment(transaction, terminalId, paymentId);
        transaction.Commit();
        return payment;
    }

    public PaymentView GetPayment(SqliteTransaction transaction, string terminalId, Guid paymentId)
    {
        Expire(transaction, terminalId, Now());
        return RequirePayment(transaction, terminalId, paymentId).View;
    }

    public PaymentView CancelPayment(string terminalId, Guid paymentId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var now = Now();
        Expire(transaction, terminalId, now);
        var payment = RequirePayment(transaction, terminalId, paymentId);
        var destination = payment.View.Status switch
        {
            PaymentStatus.Waiting => PaymentStatus.Cancelled,
            PaymentStatus.Processing => PaymentStatus.CancelRequested,
            PaymentStatus.CancelRequested or PaymentStatus.Cancelled or PaymentStatus.Expired => null,
            _ => throw new ApiException(409, "cancelamento_indisponivel", "O pagamento já tem um desfecho ou está em conciliação.")
        };

        if (destination is not null)
        {
            UpdateStatus(transaction, paymentId, destination, now, clearQr: true);
            LogEvent(transaction, paymentId, "backend:cancelamento", destination, now);
            payment = RequirePayment(transaction, terminalId, paymentId);
        }

        transaction.Commit();
        return payment.View;
    }

    public PaymentView? GetActivePayment(string terminalId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        Expire(transaction, terminalId, Now());
        var payment = ReadPayment(transaction, $"p.status IN ({ActiveStates})", null, terminalId);
        transaction.Commit();
        return payment?.View;
    }

    public PaymentJob GetPaymentJob(string terminalId, Guid paymentId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        Expire(transaction, terminalId, Now());
        var payment = RequirePayment(transaction, terminalId, paymentId);
        transaction.Commit();
        return ToJob(payment, newOperation: false);
    }

    public PaymentJob ClaimPayment(string terminalId, Guid paymentId, ClaimPaymentRequest request)
    {
        var operationId = ValidateIdentifier(request.OperacaoId, "operacaoId");
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var now = Now();
        Expire(transaction, terminalId, now);
        var payment = RequirePayment(transaction, terminalId, paymentId);
        if (payment.OperationId is not null && payment.OperationId == operationId)
        {
            transaction.Commit();
            return ToJob(payment, newOperation: false);
        }

        if (payment.View.Status != PaymentStatus.Waiting)
        {
            transaction.Commit();
            throw new ApiException(409, "pagamento_indisponivel", "O pagamento já foi assumido ou saiu da fila.");
        }

        var terminal = GetAvailableTerminal(transaction, terminalId);
        var donation = RequireDonation(transaction, terminalId, payment.View.DoacaoId);
        if (terminal.EntityId != donation.EntidadeId || terminal.SitefHost != payment.Sitef.Host ||
            terminal.SitefStore != payment.Sitef.Loja || terminal.SitefTerminal != payment.Sitef.Terminal ||
            terminal.SitefOperator != payment.Sitef.Operador)
            throw new ApiException(409, "terminal_alterado", "A configuração do terminal mudou desde a criação do pagamento.");
        if (ReadPayment(transaction, "p.operation_id = $key", operationId, terminalId) is not null)
            throw new ApiException(409, "operacao_ja_utilizada", "Utilize uma operação exclusiva por pagamento.");

        using var update = Command(transaction, """
            UPDATE payments SET status = $status, operation_id = $operation, updated_at = $now, deadline_at = $deadline
            WHERE id = $payment
            """, ("status", PaymentStatus.Processing), ("operation", operationId), ("now", Timestamp(now)),
            ("deadline", Timestamp(now.AddSeconds(options.Value.TempoLimiteSegundos))), ("payment", Id(paymentId)));
        update.ExecuteNonQuery();
        LogEvent(transaction, paymentId, "backend:assumido", PaymentStatus.Processing, now);
        payment = RequirePayment(transaction, terminalId, paymentId);
        transaction.Commit();
        return ToJob(payment, newOperation: true);
    }

    public PaymentView ReportPayment(string terminalId, Guid paymentId, ReportPaymentRequest request)
    {
        var report = NormalizeReport(request);
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(report));
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var now = Now();
        Expire(transaction, terminalId, now);
        var payment = RequirePayment(transaction, terminalId, paymentId);
        if (payment.OperationId != report.OperacaoId)
            throw new ApiException(409, "operacao_divergente", "O evento não pertence à operação que assumiu este pagamento.");

        var eventId = $"tef:{report.EventoId}";
        using var lookup = Command(transaction, """
            SELECT payload_hash FROM payment_events WHERE payment_id = $payment AND event_id = $event
            """, ("payment", Id(paymentId)), ("event", eventId));
        if (lookup.ExecuteScalar() is byte[] existingHash)
        {
            if (!CryptographicOperations.FixedTimeEquals(hash, existingHash)) throw IdempotencyConflict();
            transaction.Commit();
            return payment.View;
        }

        EnsureTransition(payment.View, report);
        if (report.Status == PaymentStatus.Approved)
        {
            var externalReference = report.ReferenciaExterna ?? payment.View.ReferenciaExterna;
            if (report.Nsu is null && payment.View.Nsu is null && externalReference is null)
                throw new ApiException(400, "referencia_obrigatoria", "A aprovação exige NSU ou referência externa.");
            if (externalReference is not null && ReadPayment(transaction,
                "p.external_reference = $key AND p.status = 'aprovado'", externalReference, terminalId) is not null)
                throw new ApiException(409, "referencia_ja_confirmada", "A referência externa já foi confirmada em outro pagamento.");
        }

        var qrCode = report.Status == PaymentStatus.Processing ? report.QrCode ?? payment.View.QrCode : null;
        using var update = Command(transaction, """
            UPDATE payments SET status = $status, updated_at = $now, qr_code = $qr,
                nsu = COALESCE($nsu, nsu), authorization_code = COALESCE($authorization, authorization_code),
                external_reference = COALESCE($reference, external_reference),
                customer_receipt = COALESCE($customer, customer_receipt),
                merchant_receipt = COALESCE($merchant, merchant_receipt)
            WHERE id = $payment
            """, ("status", report.Status), ("now", Timestamp(now)), ("qr", qrCode), ("nsu", report.Nsu),
            ("authorization", report.CodigoAutorizacao), ("reference", report.ReferenciaExterna),
            ("customer", report.ComprovanteCliente), ("merchant", report.ComprovanteEstabelecimento), ("payment", Id(paymentId)));
        update.ExecuteNonQuery();
        LogEvent(transaction, paymentId, eventId, report.Status!, now, hash);
        payment = RequirePayment(transaction, terminalId, paymentId);
        transaction.Commit();
        return payment.View;
    }

    private static DonationView ToDonationView(SqliteTransaction transaction, DonationRow donation)
    {
        var payment = ReadPayment(transaction, "p.donation_id = $key ORDER BY p.rowid DESC", Id(donation.Id), donation.TerminalId);
        var status = payment?.View.Status switch
        {
            null => "aguardando_pagamento",
            PaymentStatus.Approved => "confirmada",
            var current => current
        };
        return new DonationView(donation.Id, donation.EntidadeId, donation.Input.ValorCentavos / 100m,
            Currency, TotemOrigin, status, donation.CreatedAt, payment?.View);
    }

    private static PaymentJob ToJob(PaymentRow payment, bool newOperation)
    {
        var sitefFunction = payment.View.FormaPagamento switch
        {
            "credito" => 3,
            "debito" => 2,
            "pix" => 122,
            _ => throw new InvalidOperationException("Forma de pagamento inválida no banco.")
        };
        var value = payment.View.Valor.ToString("0.00", CultureInfo.GetCultureInfo("pt-BR"));
        return new PaymentJob(payment.View, payment.OperationId, newOperation, sitefFunction, value, payment.FiscalDate,
            payment.FiscalTime, payment.Sitef, payment.AuthorizationCode, payment.MerchantReceipt);
    }

    private Terminal GetAvailableTerminal(SqliteTransaction transaction, string terminalId)
    {
        var terminal = terminals.Find(transaction.Connection!, transaction, terminalId);
        if (terminal is not { Active: true } || terminals.FindEntity(transaction.Connection!, transaction, terminal.EntityId) is not { Active: true })
            throw new ApiException(409, "terminal_indisponivel", "O terminal precisa estar ativo e vinculado a uma entidade ativa.");
        return terminal;
    }

    private static void EnsureExpectedEntity(int entityId, int? expectedEntityId)
    {
        if (expectedEntityId is not null && entityId != expectedEntityId)
            throw new ApiException(409, "entidade_invalida", "A entidade informada não corresponde à doação ou ao terminal.");
    }

    private static string? ActiveSitefOwner(SqliteTransaction transaction, Terminal terminal)
    {
        using var lookup = Command(transaction, $"""
            SELECT terminal_id FROM payments WHERE status IN ({ActiveStates}) AND sitef_host = $host COLLATE NOCASE
                AND sitef_store = $store COLLATE NOCASE AND sitef_terminal = $sitef_terminal COLLATE NOCASE LIMIT 1
            """, ("host", terminal.SitefHost), ("store", terminal.SitefStore), ("sitef_terminal", terminal.SitefTerminal));
        return lookup.ExecuteScalar() as string;
    }

    private static void Expire(SqliteTransaction transaction, string terminalId, DateTimeOffset now)
    {
        using var lookup = Command(transaction, """
            SELECT id, status FROM payments WHERE terminal_id = $terminal AND deadline_at <= $now
              AND status IN ('aguardando_terminal', 'em_processamento', 'cancelamento_solicitado') LIMIT 1
            """, ("terminal", terminalId), ("now", Timestamp(now)));
        using var reader = lookup.ExecuteReader();
        if (!reader.Read()) return;

        var paymentId = Guid.Parse(reader.GetString(0));
        var target = reader.GetString(1) == PaymentStatus.Waiting ? PaymentStatus.Expired : PaymentStatus.Reconciling;
        reader.Close();
        UpdateStatus(transaction, paymentId, target, now, clearQr: true);
        LogEvent(transaction, paymentId, "backend:prazo", target, now);
    }

    private static void UpdateStatus(SqliteTransaction transaction, Guid paymentId, string status, DateTimeOffset now, bool clearQr)
    {
        using var update = Command(transaction, """
            UPDATE payments SET status = $status, updated_at = $now, qr_code = CASE WHEN $clear THEN NULL ELSE qr_code END
            WHERE id = $payment
            """, ("status", status), ("now", Timestamp(now)), ("clear", clearQr), ("payment", Id(paymentId)));
        update.ExecuteNonQuery();
    }

    private static void LogEvent(SqliteTransaction transaction, Guid paymentId, string eventId, string status,
        DateTimeOffset now, byte[]? hash = null)
    {
        using var log = Command(transaction, """
            INSERT INTO payment_events (payment_id, event_id, payload_hash, status, received_at)
            VALUES ($payment, $event, $hash, $status, $now)
            """, ("payment", Id(paymentId)), ("event", eventId), ("hash", hash), ("status", status), ("now", Timestamp(now)));
        log.ExecuteNonQuery();
    }

    private static DonationRow RequireDonation(SqliteTransaction transaction, string terminalId, Guid id) =>
        ReadDonation(transaction, "id = $key", Id(id), terminalId)
        ?? throw new ApiException(404, "doacao_inexistente", "Doação não encontrada.");

    private static PaymentRow RequirePayment(SqliteTransaction transaction, string terminalId, Guid id) =>
        ReadPayment(transaction, "p.id = $key", Id(id), terminalId)
        ?? throw new ApiException(404, "pagamento_inexistente", "Pagamento não encontrado.");

    private static DonationRow? ReadDonation(SqliteTransaction transaction, string predicate, string key, string terminalId)
    {
        using var select = Command(transaction, $"""
            SELECT id, entity_id, nome, cpf, celular, aceita_comunicacao, valor_centavos, created_at
            FROM donations WHERE terminal_id = $terminal AND {predicate} LIMIT 1
            """, ("terminal", terminalId), ("key", key));
        using var row = select.ExecuteReader();
        return row.Read()
            ? new DonationRow(Guid.Parse(row.GetString(0)), terminalId, row.GetInt32(1),
                new DonationInput(row.GetString(2), row.GetString(3), row.GetString(4), row.GetBoolean(5), row.GetInt64(6)),
                ReadTimestamp(row, 7))
            : null;
    }

    private static PaymentRow? ReadPayment(SqliteTransaction transaction, string predicate, string? key, string terminalId)
    {
        using var select = Command(transaction, $"""
            SELECT p.id, p.donation_id, p.method, p.status, d.valor_centavos, p.voucher, p.created_at, p.updated_at,
                   p.deadline_at, p.qr_code, p.nsu, p.external_reference, p.customer_receipt, p.operation_id,
                   p.fiscal_date, p.fiscal_time, p.sitef_host, p.sitef_store, p.sitef_terminal, p.sitef_operator,
                   p.authorization_code, p.merchant_receipt
            FROM payments p INNER JOIN donations d ON d.id = p.donation_id
            WHERE p.terminal_id = $terminal AND {predicate} LIMIT 1
            """, ("terminal", terminalId));
        if (key is not null) select.Parameters.AddWithValue("$key", key);
        using var row = select.ExecuteReader();
        if (!row.Read()) return null;
        var view = new PaymentView(Guid.Parse(row.GetString(0)), Guid.Parse(row.GetString(1)), row.GetString(2),
            row.GetString(3), row.GetInt64(4) / 100m, Currency, row.GetString(5), ReadTimestamp(row, 6),
            ReadTimestamp(row, 7), ReadTimestamp(row, 8), ReadOptional(row, 9), ReadOptional(row, 10),
            ReadOptional(row, 11), ReadOptional(row, 12));
        return new PaymentRow(view, ReadOptional(row, 13), row.GetString(14), row.GetString(15),
            new SitefSettings(row.GetString(16), row.GetString(17), row.GetString(18), row.GetString(19)),
            ReadOptional(row, 20), ReadOptional(row, 21));
    }

    private static SqliteCommand Command(SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var parameter in parameters)
            command.Parameters.AddWithValue($"${parameter.Name}", parameter.Value ?? DBNull.Value);
        return command;
    }

    private static string? ReadOptional(SqliteDataReader row, int index) => row.IsDBNull(index) ? null : row.GetString(index);

    private static DateTimeOffset ReadTimestamp(SqliteDataReader row, int index) =>
        DateTimeOffset.ParseExact(row.GetString(index), "O", CultureInfo.InvariantCulture);

    private DateTimeOffset Now() => clock.GetUtcNow().ToUniversalTime();

    private static string Timestamp(DateTimeOffset date) => date.ToString("O", CultureInfo.InvariantCulture);

    private static string Id(Guid id) => id.ToString("D");

    private static string NormalizeMethod(string? method) => method?.Trim().ToLowerInvariant() switch
    {
        "credito" or "crédito" => "credito",
        "debito" or "débito" => "debito",
        "pix" => "pix",
        _ => throw new ApiException(400, "forma_pagamento_invalida", "Informe credito, debito ou pix.")
    };

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 128 || key.Any(character => character is < '!' or > '~' or ','))
            throw new ApiException(400, "chave_idempotencia_invalida", "Informe uma chave de idempotência de até 128 caracteres ASCII visíveis.");
    }

    private static string ValidateIdentifier(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not (':' or '.' or '_' or '-')))
            throw new ApiException(400, "identificador_invalido", $"Informe {field} com até 128 caracteres alfanuméricos ou os separadores : . _ -.");
        return value;
    }

    private static ReportPaymentRequest NormalizeReport(ReportPaymentRequest request)
    {
        var status = request.Status?.Trim().ToLowerInvariant();
        if (status is not (PaymentStatus.Processing or PaymentStatus.Reconciling or PaymentStatus.Approved or PaymentStatus.Declined or PaymentStatus.Cancelled))
            throw new ApiException(400, "status_tef_invalido", "Informe um status aceito para eventos do SiTef.");

        return new ReportPaymentRequest(ValidateIdentifier(request.OperacaoId, "operacaoId"),
            ValidateIdentifier(request.EventoId, "eventoId"), status, Optional(request.Nsu, 128, "nsu"),
            Optional(request.CodigoAutorizacao, 128, "codigoAutorizacao"), Optional(request.ReferenciaExterna, 128, "referenciaExterna"),
            Optional(request.QrCode, 4096, "qrCode"), Optional(request.ComprovanteCliente, 8192, "comprovanteCliente"),
            Optional(request.ComprovanteEstabelecimento, 8192, "comprovanteEstabelecimento"));
    }

    private static void EnsureTransition(PaymentView payment, ReportPaymentRequest report)
    {
        if (PaymentStatus.IsFinal(payment.Status) || payment.Status == PaymentStatus.Waiting ||
            (report.Status == PaymentStatus.Processing && payment.Status != PaymentStatus.Processing))
            throw new ApiException(409, "transicao_pagamento_invalida", "O evento é incompatível com a situação do pagamento.");
        if (report.QrCode is not null && (payment.FormaPagamento != "pix" || report.Status != PaymentStatus.Processing))
            throw new ApiException(400, "qr_code_invalido", "O QR Code só é aceito enquanto um Pix está em processamento.");
        if ((report.ComprovanteCliente is not null || report.ComprovanteEstabelecimento is not null) && report.Status != PaymentStatus.Approved)
            throw new ApiException(400, "comprovante_invalido", "Comprovantes só podem ser registrados no evento final de aprovação.");
        if ((payment.Nsu is not null && report.Nsu is not null && payment.Nsu != report.Nsu) ||
            (payment.ReferenciaExterna is not null && report.ReferenciaExterna is not null && payment.ReferenciaExterna != report.ReferenciaExterna))
            throw new ApiException(409, "referencia_divergente", "O evento diverge das referências registradas para a operação.");
    }

    private static string? Optional(string? value, int maximumLength, string field)
    {
        var normalized = value?.Trim();
        if (normalized?.Length > maximumLength || normalized?.Contains('\0') == true)
            throw new ApiException(400, "campo_tef_invalido", $"O campo {field} aceita até {maximumLength} caracteres.");
        return string.IsNullOrEmpty(normalized) ? null : normalized;
    }

    private static ApiException IdempotencyConflict() =>
        new(409, "conflito_idempotencia", "O identificador já foi utilizado com outros dados.");

    private sealed record DonationRow(Guid Id, string TerminalId, int EntidadeId, DonationInput Input, DateTimeOffset CreatedAt);

    private sealed record PaymentRow(PaymentView View, string? OperationId, string FiscalDate, string FiscalTime,
        SitefSettings Sitef, string? AuthorizationCode, string? MerchantReceipt);
}
