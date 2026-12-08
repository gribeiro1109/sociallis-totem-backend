using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sociallis.Totem.Api.Data;
using Sociallis.Totem.Api.Payments;

namespace Sociallis.Totem.Api.Shop;

public sealed class ShopOrders(TotemDatabase database, PaymentStore payments, TimeProvider clock)
{
    public const string DonationCode = "DOACAO";
    public const string Schema = """
        CREATE TABLE shop_orders (
            sale_number INTEGER PRIMARY KEY AUTOINCREMENT,
            terminal_id TEXT NOT NULL REFERENCES terminals(id),
            store_code TEXT NOT NULL,
            order_id TEXT NOT NULL,
            display_id TEXT NOT NULL,
            donation_id TEXT NOT NULL UNIQUE REFERENCES donations(id),
            notes TEXT NOT NULL,
            item_description TEXT NOT NULL,
            request_hash BLOB NOT NULL,
            closed_at TEXT,
            UNIQUE (terminal_id, store_code, order_id)
        );
        CREATE INDEX ix_shop_orders_display ON shop_orders(terminal_id, store_code, display_id, sale_number DESC);
        """;

    public ShopOrderResult Create(string terminalId, string storeCode, ShopOrderRequest request)
    {
        EnsureStore(storeCode, request.StoreCode);
        var orderId = Identifier(request.OrderId, "order_id");
        var displayId = request.DisplayId is null ? orderId : Identifier(request.DisplayId, "display_id");
        var notes = Text(request.Notes, 1000, "notes");
        var itemDescription = ValidateItem(request.Items, request.TotalAmount);
        if (request.TotalDiscount != 0)
            throw new ApiException(400, "desconto_indisponivel", "Informe total_discount igual a zero para doações.");
        if (request.OrderMethod is { } method
            && (method.Scheduled || method.Mode?.Trim().ToUpperInvariant() is not ("TAKEOUT" or "COUNTER" or "BALCAO" or "BALCÃO")))
            throw new ApiException(400, "order_method_invalido", "Informe TAKEOUT ou balcão sem agendamento.");

        var customer = request.Customer ?? throw new ApiException(400, "customer_obrigatorio", "Informe o doador em customer.");
        var donationRequest = new CreateDonationRequest(customer.Name, customer.Cpf ?? customer.Id, customer.Phone,
            customer.AcceptReceiveCommunication, request.TotalAmount);
        var input = DonationInput.Normalize(donationRequest);
        var paymentMethod = ValidatePayment(request.PaymentTypes, request.TotalAmount);
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { displayId, notes, itemDescription, input, paymentMethod }));

        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var previous = ReadOrder(transaction, terminalId, storeCode, orderId, exact: true);
        if (previous is not null)
        {
            transaction.Commit();
            return new(!CryptographicOperations.FixedTimeEquals(fingerprint, previous.RequestHash), previous.SaleNumber);
        }

        var operationKey = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { storeCode, orderId })));
        var donation = payments.CreateDonation(transaction, terminalId, donationRequest, $"shop.order.{operationKey}");
        if (paymentMethod is not null)
            payments.StartPayment(transaction, terminalId, donation.Id, new(paymentMethod), $"shop.payment.{operationKey}");

        using var insert = CreateCommand(transaction, """
            INSERT INTO shop_orders (terminal_id, store_code, order_id, display_id, donation_id, notes, item_description, request_hash)
            VALUES ($terminal, $store, $order, $display, $donation, $notes, $description, $hash)
            RETURNING sale_number;
            """, ("terminal", terminalId), ("store", storeCode), ("order", orderId), ("display", displayId),
            ("donation", donation.Id.ToString("D")), ("notes", notes), ("description", itemDescription), ("hash", fingerprint));
        var number = Convert.ToInt64(insert.ExecuteScalar(), CultureInfo.InvariantCulture);
        transaction.Commit();
        return new(false, number);
    }

    public ShopSale Get(string terminalId, string storeCode, string? reference, bool exact)
    {
        var selector = Identifier(reference, exact ? "order_id" : "table");
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var order = RequireOrder(transaction, terminalId, storeCode, selector, exact);
        var donation = payments.GetDonation(transaction, terminalId, order.DonationId);
        var paid = donation.Pagamento is { Status: PaymentStatus.Approved } approved
            ? new[] { new ShopPaymentType("PARTNER_PAYMENT", approved.Valor, 0, approved.FormaPagamento, "ONLINE") }
            : [];
        var result = new ShopSale(order.Customer, donation.CriadaEm, order.Notes, 0, 0, "", "", donation.Valor,
            1, [new(order.ItemDescription, 1, donation.Valor, DonationCode, "N", [])], paid,
            order.OrderId, order.DisplayId, storeCode, order.SaleNumber, order.DonationId,
            order.ClosedAt is null ? donation.Status : "closed", order.ClosedAt, donation.Pagamento);
        transaction.Commit();
        return result;
    }

    public ShopCloseResult Close(string terminalId, string storeCode, string? store, string? orderId)
    {
        EnsureStore(storeCode, store);
        var identifier = Identifier(orderId, "order_id");
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var order = RequireOrder(transaction, terminalId, storeCode, identifier, exact: true);
        DateTimeOffset closedAt;

        if (order.ClosedAt is { } previousClose)
        {
            closedAt = previousClose;
        }
        else
        {
            var donation = payments.GetDonation(transaction, terminalId, order.DonationId);
            if (donation.Pagamento?.Status != PaymentStatus.Approved)
            {
                transaction.Commit();
                throw new ApiException(409, "pagamento_nao_confirmado", "Aguarde a confirmação do pagamento para fechar o pedido.");
            }

            closedAt = clock.GetUtcNow();
            using var update = CreateCommand(transaction, "UPDATE shop_orders SET closed_at = $date WHERE sale_number = $number;",
                ("date", closedAt.ToString("O", CultureInfo.InvariantCulture)), ("number", order.SaleNumber));
            update.ExecuteNonQuery();
        }

        transaction.Commit();
        return new("closed", order.OrderId, storeCode, order.SaleNumber, closedAt);
    }

    private static string ValidateItem(ShopOrderItem?[]? items, decimal total)
    {
        if (items is not [{ } item] || item.IntegrationCode != DonationCode || item.Quantity != 1
            || item.UnitPrice != total || item.ChoiceItems is { Length: > 0 })
            throw new ApiException(400, "item_doacao_invalido", "Envie um item DOACAO de quantidade 1 e preço igual a total_amount.");
        var description = Text(item.Description, 160, "desc_item");
        return description.Length > 0 ? description : "Doação";
    }

    private static string? ValidatePayment(ShopPaymentType?[]? types, decimal total)
    {
        if (types is null or [])
            return null;
        if (types is not [{ } payment] || payment.Amount != total || payment.ChangeFor != 0)
            throw new ApiException(400, "payment_types_invalido", "Envie um meio de pagamento sem troco com amount igual a total_amount.");
        if ((payment.Code is not null && !string.Equals(payment.Code, "PARTNER_PAYMENT", StringComparison.OrdinalIgnoreCase))
            || (payment.Type is not null && !string.Equals(payment.Type, "ONLINE", StringComparison.OrdinalIgnoreCase)))
            throw new ApiException(400, "payment_types_invalido", "Use PARTNER_PAYMENT e ONLINE no pagamento Shop.");

        return payment.Complement?.Trim().ToLowerInvariant() switch
        {
            "pix" => "pix",
            "credito" or "crédito" => "credito",
            "debito" or "débito" => "debito",
            _ => throw new ApiException(400, "forma_pagamento_invalida", "Informe pix, credito ou debito em payment_types.complement.")
        };
    }

    private static void EnsureStore(string expected, string? given)
    {
        var store = Identifier(given, "cod_store");
        if (store != expected)
            throw new ApiException(403, "loja_invalida", "O parceiro não tem acesso ao código de loja informado.");
    }

    private static string Identifier(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128
            || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':')))
            throw new ApiException(400, "identificador_invalido", $"Informe um valor válido para {name}.");
        return value;
    }

    private static string Text(string? value, int maximum, string name)
    {
        var text = value?.Trim() ?? "";
        if (text.Length > maximum || text.Contains('\0'))
            throw new ApiException(400, "texto_invalido", $"O campo {name} aceita até {maximum} caracteres.");
        return text;
    }

    private static Order RequireOrder(SqliteTransaction transaction, string terminal, string store, string reference, bool exact) =>
        ReadOrder(transaction, terminal, store, reference, exact)
        ?? throw new ApiException(404, "pedido_nao_encontrado", "Pedido não encontrado para este parceiro.");

    private static Order? ReadOrder(SqliteTransaction transaction, string terminal, string store, string reference, bool exact)
    {
        var filter = exact
            ? "o.order_id = $reference"
            : "(o.display_id = $reference OR o.order_id = $reference OR o.sale_number = $reference)";
        using var select = CreateCommand(transaction, $"""
            SELECT o.sale_number, o.order_id, o.display_id, o.donation_id, o.notes, o.item_description,
                   o.request_hash, o.closed_at, d.nome
            FROM shop_orders o JOIN donations d ON d.id = o.donation_id
            WHERE o.terminal_id = $terminal AND o.store_code = $store AND {filter}
            ORDER BY CASE WHEN o.display_id = $reference THEN 0 WHEN o.order_id = $reference THEN 1 ELSE 2 END,
                     o.sale_number DESC LIMIT 1;
            """, ("terminal", terminal), ("store", store), ("reference", reference));
        using var row = select.ExecuteReader();
        if (!row.Read())
            return null;

        return new(row.GetInt64(0), row.GetString(1), row.GetString(2), Guid.Parse(row.GetString(3)), row.GetString(4),
            row.GetString(5), (byte[])row.GetValue(6),
            row.IsDBNull(7) ? null : DateTimeOffset.ParseExact(row.GetString(7), "O", CultureInfo.InvariantCulture), row.GetString(8));
    }

    private static SqliteCommand CreateCommand(SqliteTransaction transaction, string query, params (string Name, object Value)[] parameters)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = query;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue($"${name}", value);
        return command;
    }

    private sealed record Order(long SaleNumber, string OrderId, string DisplayId, Guid DonationId, string Notes,
        string ItemDescription, byte[] RequestHash, DateTimeOffset? ClosedAt, string Customer);
}
