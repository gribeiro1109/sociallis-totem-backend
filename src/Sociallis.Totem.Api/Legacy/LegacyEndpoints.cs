using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Sociallis.Totem.Api.Data;
using Sociallis.Totem.Api.Payments;
using Sociallis.Totem.Api.Security;
using Sociallis.Totem.Api.Terminals;

namespace Sociallis.Totem.Api.Legacy;

public sealed record LegacyPersonRequest(
    string? Nome,
    string? Cpfcnpj,
    [property: JsonPropertyName("numero_Telefone")] string? NumeroTelefone,
    [property: JsonPropertyName("aceita_Receber_Comunicacao")] bool AceitaReceberComunicacao,
    string? Entidade);

public sealed record LegacyDonationRequest(
    string? Valor,
    [property: JsonPropertyName("data_Doacao")] string? DataDoacao,
    [property: JsonPropertyName("origem_Doacao")] int OrigemDoacao,
    [property: JsonPropertyName("id_Pessoa")] string? IdPessoa,
    [property: JsonPropertyName("id_entidade")] string? IdEntidade);

public static class LegacyEndpoints
{
    private static readonly string[] LegacyDateFormats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK"];

    public const string Schema = """
        CREATE TABLE legacy_people (
            id INTEGER PRIMARY KEY,
            terminal_id TEXT NOT NULL REFERENCES terminals(id),
            entity_id INTEGER NOT NULL REFERENCES entities(id),
            name TEXT NOT NULL,
            cpf TEXT NOT NULL,
            phone TEXT NOT NULL,
            opt_in INTEGER NOT NULL,
            UNIQUE (terminal_id, entity_id, name, cpf, phone, opt_in)
        );
        """;

    public static void MapLegacyEndpoints(this WebApplication app)
    {
        var legacy = app.MapGroup("/totemApi").RequireAuthorization(TotemPolicies.Integration)
            .WithTags("Compatibilidade legada");
        legacy.MapPost("/Pessoa/InserirPessoa", InsertPerson)
            .WithSummary("Registra a pessoa e retorna o ID no corpo como texto")
            .Produces<string>(contentType: "text/plain").ProducesProblem(400);
        legacy.MapPost("/Doacao/InserirDoacao", InsertDonation)
            .WithSummary("Registra a intenção de doação referente à pessoa")
            .Produces<DonationView>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(409);
    }

    private static IResult InsertPerson(LegacyPersonRequest request, ClaimsPrincipal user,
        TotemDatabase database, TerminalDirectory terminals)
    {
        var terminalId = TotemIdentity.TerminalId(user);
        var entityId = ParseEntity(request.Entidade);
        var person = DonationInput.Normalize(new(request.Nome, request.Cpfcnpj, request.NumeroTelefone,
            request.AceitaReceberComunicacao, 0.01m));

        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        if (terminals.Find(connection, transaction, terminalId) is not { Active: true } terminal
            || terminal.EntityId != entityId
            || terminals.FindEntity(connection, transaction, entityId) is not { Active: true })
            throw new ApiException(404, "entidade_nao_encontrada", "Entidade ativa do terminal não encontrada.");

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO legacy_people (terminal_id, entity_id, name, cpf, phone, opt_in)
            VALUES ($terminal, $entity, $name, $cpf, $phone, $opt_in)
            ON CONFLICT (terminal_id, entity_id, name, cpf, phone, opt_in) DO UPDATE SET name = excluded.name
            RETURNING id;
            """;
        command.Parameters.AddWithValue("$terminal", terminalId);
        command.Parameters.AddWithValue("$entity", entityId);
        command.Parameters.AddWithValue("$name", person.Nome);
        command.Parameters.AddWithValue("$cpf", person.Cpf);
        command.Parameters.AddWithValue("$phone", person.Celular);
        command.Parameters.AddWithValue("$opt_in", person.AceitaComunicacao);
        var id = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        transaction.Commit();
        return Results.Text(id.ToString(CultureInfo.InvariantCulture));
    }

    private static IResult InsertDonation(LegacyDonationRequest request, ClaimsPrincipal user,
        [FromHeader(Name = "Idempotency-Key")] string? key, TotemDatabase database, PaymentStore payments)
    {
        if (request.OrigemDoacao != 1)
            throw new ApiException(400, "origem_invalida", "A origem da doação pelo totem é 1.");
        if (request.DataDoacao is not { Length: >= 20 and <= 40 } date
            || (!date.EndsWith('Z') && date.LastIndexOfAny(['+', '-']) <= 10)
            || !DateTimeOffset.TryParseExact(date, LegacyDateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new ApiException(400, "data_invalida", "Informe data_Doacao em formato ISO 8601.");

        var terminalId = TotemIdentity.TerminalId(user);
        var entityId = ParseEntity(request.IdEntidade);
        if (!long.TryParse(request.IdPessoa, NumberStyles.None, CultureInfo.InvariantCulture, out var personId) || personId <= 0)
            throw new ApiException(400, "pessoa_invalida", "Informe o ID retornado em InserirPessoa.");
        var value = ParseValue(request.Valor);
        var person = ReadPerson(database, terminalId, entityId, personId, value);
        var hashData = key ?? string.Create(CultureInfo.InvariantCulture, $"{personId}|{value:0.00}|{request.DataDoacao}");
        if (key is not null && (key.Length is < 1 or > 128 || key.Any(character => character is < '!' or > '~' or ',')))
            throw new ApiException(400, "chave_idempotencia_invalida", "Informe uma chave de até 128 caracteres ASCII visíveis.");
        var scopedKey = $"legacy.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashData)))}";
        return Results.Ok(payments.CreateDonation(terminalId, person, scopedKey, entityId));
    }

    private static CreateDonationRequest ReadPerson(TotemDatabase database, string terminalId, int entityId, long personId, decimal value)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name, cpf, phone, opt_in FROM legacy_people
            WHERE id = $id AND terminal_id = $terminal AND entity_id = $entity;
            """;
        command.Parameters.AddWithValue("$id", personId);
        command.Parameters.AddWithValue("$terminal", terminalId);
        command.Parameters.AddWithValue("$entity", entityId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new ApiException(404, "pessoa_nao_encontrada", "Pessoa não encontrada para o terminal e a entidade.");
        return new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), value);
    }

    private static int ParseEntity(string? input) =>
        int.TryParse(input?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var entityId) && entityId > 0
            ? entityId
            : throw new ApiException(400, "entidade_invalida", "Informe o ID numérico da entidade.");

    private static decimal ParseValue(string? input)
    {
        if (input is not { Length: > 0 and <= 14 }
            || !decimal.TryParse(input.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
            throw new ApiException(400, "valor_invalido", "Informe o valor em reais, sem separador de milhar.");
        return value;
    }
}
