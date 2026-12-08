using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Sociallis.Totem.Api.Security;

namespace Sociallis.Totem.Api.Payments;

public static class DonationEndpoints
{
    public static void MapDonationEndpoints(this WebApplication app)
    {
        var donations = app.MapGroup("/api/v1/doacoes").RequireAuthorization(TotemPolicies.Kiosk).WithTags("Doações");
        donations.MapPost("", Create)
            .WithSummary("Registra a intenção de doação")
            .ProducesProblem(400).ProducesProblem(409);
        donations.MapGet("/{doacaoId:guid}", GetDonation)
            .WithSummary("Consulta a doação do próprio terminal")
            .ProducesProblem(404);
        donations.MapPost("/{doacaoId:guid}/pagamentos", Start)
            .WithSummary("Solicita pagamento via TEF")
            .ProducesProblem(400).ProducesProblem(404).ProducesProblem(409);

        var payments = app.MapGroup("/api/v1/pagamentos").RequireAuthorization(TotemPolicies.Kiosk).WithTags("Pagamentos");
        payments.MapGet("/{pagamentoId:guid}", GetPayment)
            .WithSummary("Consulta o estado de um pagamento")
            .ProducesProblem(404);
        payments.MapPost("/{pagamentoId:guid}/cancelar", Cancel)
            .WithSummary("Solicita o cancelamento de um pagamento")
            .ProducesProblem(404).ProducesProblem(409);
    }

    private static Created<DonationView> Create(
        CreateDonationRequest request, [FromHeader(Name = "Idempotency-Key")] string? key,
        ClaimsPrincipal user, HttpResponse response, PaymentStore store)
    {
        response.Headers.CacheControl = "no-store";
        var result = store.CreateDonation(TotemIdentity.TerminalId(user), request, ClientKey(key));
        return TypedResults.Created($"/api/v1/doacoes/{result.Id}", result);
    }

    private static Ok<DonationView> GetDonation(Guid doacaoId, ClaimsPrincipal user, HttpResponse response, PaymentStore store)
    {
        response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(store.GetDonation(TotemIdentity.TerminalId(user), doacaoId));
    }

    private static Created<PaymentView> Start(
        Guid doacaoId, StartPaymentRequest request, [FromHeader(Name = "Idempotency-Key")] string? key,
        ClaimsPrincipal user, HttpResponse response, PaymentStore store)
    {
        response.Headers.CacheControl = "no-store";
        var result = store.StartPayment(TotemIdentity.TerminalId(user), doacaoId, request, ClientKey(key));
        return TypedResults.Created($"/api/v1/pagamentos/{result.Id}", result);
    }

    private static Ok<PaymentView> GetPayment(Guid pagamentoId, ClaimsPrincipal user, HttpResponse response, PaymentStore store)
    {
        response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(store.GetPayment(TotemIdentity.TerminalId(user), pagamentoId));
    }

    private static Ok<PaymentView> Cancel(Guid pagamentoId, ClaimsPrincipal user, HttpResponse response, PaymentStore store)
    {
        response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(store.CancelPayment(TotemIdentity.TerminalId(user), pagamentoId));
    }

    private static string ClientKey(string? key)
    {
        if (key is not { Length: >= 1 and <= 128 } || key.Any(character => character is < '!' or > '~' or ','))
            throw new ApiException(400, "chave_idempotencia_invalida", "Informe uma chave de idempotência de até 128 caracteres ASCII visíveis.");
        return $"native.{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))}";
    }
}
