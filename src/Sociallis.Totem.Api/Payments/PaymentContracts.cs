namespace Sociallis.Totem.Api.Payments;

public sealed record CreateDonationRequest(
    string? Nome, string? Cpf, string? Celular, bool AceitaReceberComunicacao, decimal Valor);

public sealed record StartPaymentRequest(string? FormaPagamento);

public sealed record DonationView(
    Guid Id, int EntidadeId, decimal Valor, string Moeda, int OrigemDoacao, string Status,
    DateTimeOffset CriadaEm, PaymentView? Pagamento);

public sealed record PaymentView(
    Guid Id, Guid DoacaoId, string FormaPagamento, string Status, decimal Valor, string Moeda,
    string CupomFiscal, DateTimeOffset CriadoEm, DateTimeOffset AtualizadoEm, DateTimeOffset PrazoEm,
    string? QrCode, string? Nsu, string? ReferenciaExterna, string? ComprovanteCliente);

public sealed record ClaimPaymentRequest(string? OperacaoId);

public sealed record ReportPaymentRequest(
    string? OperacaoId, string? EventoId, string? Status, string? Nsu, string? CodigoAutorizacao,
    string? ReferenciaExterna, string? QrCode, string? ComprovanteCliente, string? ComprovanteEstabelecimento);

public sealed record PaymentJob(
    PaymentView Pagamento, string? OperacaoId, bool NovaOperacao, int FuncaoSitef, string ValorSitef,
    string DataFiscal, string HoraFiscal, SitefSettings Sitef, string? CodigoAutorizacao, string? ComprovanteEstabelecimento);

public sealed record SitefSettings(string Host, string Loja, string Terminal, string Operador);

public sealed class PaymentOptions
{
    public int TempoLimiteSegundos { get; set; } = 240;

    public string FusoHorario { get; set; } = "America/Sao_Paulo";
}

public static class PaymentStatus
{
    public const string Waiting = "aguardando_terminal";
    public const string Processing = "em_processamento";
    public const string CancelRequested = "cancelamento_solicitado";
    public const string Reconciling = "em_conciliacao";
    public const string Approved = "aprovado";
    public const string Declined = "recusado";
    public const string Cancelled = "cancelado";
    public const string Expired = "expirado";

    internal static bool IsFinal(string state) => state is Approved or Declined or Cancelled or Expired;
}
