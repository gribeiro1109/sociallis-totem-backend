using System.Text.Json.Serialization;
using Sociallis.Totem.Api.Payments;

namespace Sociallis.Totem.Api.Shop;

public sealed record ShopOrderRequest(
    [property: JsonPropertyName("order_id")] string? OrderId,
    [property: JsonPropertyName("display_id")] string? DisplayId,
    [property: JsonPropertyName("cod_store")] string? StoreCode,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
    string? Notes,
    [property: JsonPropertyName("total_discount")] decimal TotalDiscount,
    [property: JsonPropertyName("total_amount")] decimal TotalAmount,
    ShopCustomer? Customer,
    [property: JsonPropertyName("order_method")] ShopOrderMethod? OrderMethod,
    ShopOrderItem?[]? Items,
    [property: JsonPropertyName("payment_types")] ShopPaymentType?[]? PaymentTypes);

public sealed record ShopCustomer(
    string? Id, string? Name, string? Phone, string? Cpf,
    [property: JsonPropertyName("accept_receive_communication")] bool AcceptReceiveCommunication);

public sealed record ShopOrderMethod(
    string? Mode, bool Scheduled, [property: JsonPropertyName("delivery_date_time")] DateTimeOffset? DeliveryDateTime);

public sealed record ShopOrderItem(
    [property: JsonPropertyName("integration_code")] string? IntegrationCode,
    [property: JsonPropertyName("desc_item")] string? Description,
    int Quantity, [property: JsonPropertyName("unit_price")] decimal UnitPrice,
    string? Notes, [property: JsonPropertyName("choice_items")] object?[]? ChoiceItems);

public sealed record ShopPaymentType(
    string? Code, decimal Amount, [property: JsonPropertyName("change_for")] decimal ChangeFor,
    string? Complement, string? Type);

public sealed record ShopOrderResult(bool Conflict, [property: JsonPropertyName("sale_number")] long SaleNumber);

public sealed record ShopCloseRequest(
    [property: JsonPropertyName("order_id")] string? OrderId,
    [property: JsonPropertyName("cod_store")] string? StoreCode);

public sealed record ShopFiscalRequest(
    [property: JsonPropertyName("order_id")] string? OrderId,
    [property: JsonPropertyName("cod_store")] string? StoreCode,
    [property: JsonPropertyName("customer_cpf")] string? CustomerCpf,
    string? Email);

public sealed record ShopCatalogItem(string Tipo, string Categoria, string Tamanho,
    [property: JsonPropertyName("id_store_item")] int StoreItemId, string Item, decimal Price,
    [property: JsonPropertyName("codigo_saipos")] string CodigoSaipos,
    [property: JsonPropertyName("store_item_enabled")] string StoreItemEnabled,
    [property: JsonPropertyName("item_type")] string ItemType,
    [property: JsonPropertyName("variable_price")] bool VariablePrice);

public sealed record ShopCloseResult(
    string Status,
    [property: JsonPropertyName("order_id")] string OrderId,
    [property: JsonPropertyName("cod_store")] string StoreCode,
    [property: JsonPropertyName("sale_number")] long SaleNumber,
    [property: JsonPropertyName("closed_at")] DateTimeOffset ClosedAt);

public sealed record ShopSaleItem(
    [property: JsonPropertyName("desc_sale_item")] string Description,
    int Quantity,
    [property: JsonPropertyName("unit_price")] decimal UnitPrice,
    [property: JsonPropertyName("integration_code")] string IntegrationCode,
    string Deleted,
    [property: JsonPropertyName("choice_items")] object[] ChoiceItems);

public sealed record ShopSale(
    string Customer,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    string Notes, decimal TotalDiscount, decimal TotalIncrease, string DiscountReason, string IncreaseReason,
    decimal TotalValue, int TotalItems, ShopSaleItem[] Items, ShopPaymentType[] PaymentsAlreadyMade,
    [property: JsonPropertyName("order_id")] string OrderId,
    [property: JsonPropertyName("display_id")] string DisplayId,
    [property: JsonPropertyName("cod_store")] string StoreCode,
    [property: JsonPropertyName("sale_number")] long SaleNumber,
    [property: JsonPropertyName("donation_id")] Guid DonationId,
    string Status, [property: JsonPropertyName("closed_at")] DateTimeOffset? ClosedAt, PaymentView? Payment);
