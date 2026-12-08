using System.Security.Claims;
using Sociallis.Totem.Api.Security;

namespace Sociallis.Totem.Api.Terminals;

public sealed record EntityRequest(string? Nome, bool Ativa = true);

public sealed record EntityResponse(int Id, string Nome, bool Ativa);

public sealed record LegacyEntityResponse(int Id, string NomeCliente);

public sealed record TerminalRequest(
    int EntidadeId,
    string? Nome,
    string? SitefHost = null,
    string? SitefLoja = null,
    string? SitefTerminal = null,
    string? SitefOperador = null,
    bool Ativo = true);

public sealed record TerminalResponse(
    string Id,
    int EntidadeId,
    string Nome,
    string? SitefHost,
    string? SitefLoja,
    string? SitefTerminal,
    string? SitefOperador,
    bool Ativo);

public sealed record TerminalContext(string Id, int EntidadeId, string Nome);

public static class TerminalEndpoints
{
    public static IEndpointRouteBuilder MapTerminalEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/v1/entidades", (TerminalDirectory directory) =>
                directory.ListEntities(includeInactive: false).Select(ToEntityResponse).ToArray())
            .AllowAnonymous()
            .WithTags("Entidades");

        routes.MapGet("/totemApi/Home/ListarEntidades", (TerminalDirectory directory) =>
                directory.ListEntities(includeInactive: false).Select(entity => new LegacyEntityResponse(entity.Id, entity.Name)).ToArray())
            .RequireAuthorization(TotemPolicies.Integration)
            .WithTags("Compatibilidade legada");

        routes.MapGet("/api/v1/terminal", (ClaimsPrincipal user, TerminalDirectory directory) =>
            {
                var terminal = directory.FindActive(TotemIdentity.TerminalId(user));
                if (terminal is null)
                    throw new ApiException(404, "terminal_nao_encontrado", "Terminal ativo não encontrado.");
                return new TerminalContext(terminal.Id, terminal.EntityId, terminal.Name);
            })
            .RequireAuthorization(TotemPolicies.Kiosk)
            .WithTags("Terminais");

        var entities = routes.MapGroup("/api/v1/admin/entidades")
            .RequireAuthorization(TotemPolicies.Admin)
            .WithTags("Administração de entidades");

        entities.MapGet("", (TerminalDirectory directory) =>
            directory.ListEntities(includeInactive: true).Select(ToEntityResponse).ToArray());
        entities.MapGet("/{entidadeId:int}", (int entidadeId, TerminalDirectory directory) =>
            ToEntityResponse(directory.FindEntity(entidadeId) ?? throw new ApiException(404, "entidade_nao_encontrada", "Entidade não encontrada.")));
        entities.MapPut("/{entidadeId:int}", (int entidadeId, EntityRequest request, TerminalDirectory directory) =>
        {
            if (entidadeId <= 0)
                throw new ApiException(400, "entidade_invalida", "O ID da entidade deve ser um inteiro positivo.");
            var entity = new Entity(entidadeId, ValidateName(request.Nome), request.Ativa);
            return ToEntityResponse(directory.SaveEntity(entity));
        });

        var terminals = routes.MapGroup("/api/v1/admin/terminais")
            .RequireAuthorization(TotemPolicies.Admin)
            .WithTags("Administração de terminais");

        terminals.MapGet("", (TerminalDirectory directory) => directory.ListTerminals().Select(ToTerminalResponse).ToArray());
        terminals.MapGet("/{terminalId}", (string terminalId, TerminalDirectory directory) =>
            ToTerminalResponse(directory.Find(terminalId) ?? throw new ApiException(404, "terminal_nao_encontrado", "Terminal não encontrado.")));
        terminals.MapPut("/{terminalId}", (string terminalId, TerminalRequest request, TerminalDirectory directory) =>
        {
            if (terminalId.Length is < 1 or > 64 || !char.IsAsciiLetterOrDigit(terminalId[0]) ||
                terminalId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
                throw new ApiException(400, "terminal_invalido", "O ID do terminal deve começar com uma letra ou número e ter até 64 letras ASCII, números, hífens ou sublinhados.");
            if (request.EntidadeId <= 0)
                throw new ApiException(400, "entidade_invalida", "O ID da entidade deve ser um inteiro positivo.");

            var host = ValidateSitefField(request.SitefHost, 255);
            var store = ValidateSitefField(request.SitefLoja, 64);
            var sitefTerminal = ValidateSitefField(request.SitefTerminal, 64);
            var sitefOperator = ValidateSitefField(request.SitefOperador, 120);
            var sitefFields = new[] { host, store, sitefTerminal, sitefOperator };
            if (sitefFields.Any(value => value is null) && sitefFields.Any(value => value is not null))
                throw new ApiException(400, "configuracao_sitef_incompleta", "Informe o host, a loja, o terminal e o operador SiTef juntos.");

            var terminal = new Terminal(terminalId, request.EntidadeId, ValidateName(request.Nome),
                host, store, sitefTerminal, sitefOperator, request.Ativo);
            return ToTerminalResponse(directory.SaveTerminal(terminal));
        });

        return routes;
    }

    private static EntityResponse ToEntityResponse(Entity entity) => new(entity.Id, entity.Name, entity.Active);

    private static TerminalResponse ToTerminalResponse(Terminal terminal) =>
        new(terminal.Id, terminal.EntityId, terminal.Name, terminal.SitefHost, terminal.SitefStore,
            terminal.SitefTerminal, terminal.SitefOperator, terminal.Active);

    private static string ValidateName(string? value)
    {
        var name = value?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 160 || name.Any(char.IsControl))
            throw new ApiException(400, "nome_invalido", "Informe um nome de até 160 caracteres.");
        return name;
    }

    private static string? ValidateSitefField(string? value, int maximumLength)
    {
        var field = value?.Trim();
        if (string.IsNullOrEmpty(field))
            return null;
        if (field.Length > maximumLength || field.Any(char.IsControl))
            throw new ApiException(400, "configuracao_sitef_invalida", "Um dos campos da configuração SiTef é inválido.");
        return field;
    }
}
