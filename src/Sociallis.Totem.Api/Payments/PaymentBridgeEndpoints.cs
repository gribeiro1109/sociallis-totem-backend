using Microsoft.AspNetCore.Http.HttpResults;
using Sociallis.Totem.Api.Security;

namespace Sociallis.Totem.Api.Payments;

public static class PaymentBridgeEndpoints
{
    public static IEndpointRouteBuilder MapPaymentBridgeEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var bridge = endpoints.MapGroup("/api/v1/tef/pagamentos")
            .RequireAuthorization(TotemPolicies.Bridge)
            .WithTags("Integração SiTef");

        bridge.MapGet("/ativo", Results<Ok<PaymentView>, NoContent> (HttpContext context, PaymentStore store) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var payment = store.GetActivePayment(TotemIdentity.TerminalId(context.User));
            return payment is null ? TypedResults.NoContent() : TypedResults.Ok(payment);
        }).WithSummary("Consultar o pagamento ativo do terminal");

        bridge.MapGet("/{pagamentoId:guid}", (HttpContext context, Guid pagamentoId, PaymentStore store) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return TypedResults.Ok(store.GetPaymentJob(TotemIdentity.TerminalId(context.User), pagamentoId));
        }).WithSummary("Consultar a operação e os comprovantes do terminal");

        bridge.MapPost("/{pagamentoId:guid}/assumir", (HttpContext context, Guid pagamentoId,
            ClaimPaymentRequest request, PaymentStore store) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return TypedResults.Ok(store.ClaimPayment(TotemIdentity.TerminalId(context.User), pagamentoId, request));
        }).WithSummary("Identificar a operação SiTef responsável pelo pagamento");

        bridge.MapPost("/{pagamentoId:guid}/eventos", (HttpContext context, Guid pagamentoId,
            ReportPaymentRequest request, PaymentStore store) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return TypedResults.Ok(store.ReportPayment(TotemIdentity.TerminalId(context.User), pagamentoId, request));
        }).WithSummary("Registrar QR Pix, resultado ou conciliação da operação SiTef");

        return endpoints;
    }
}
