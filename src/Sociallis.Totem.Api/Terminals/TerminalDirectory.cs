using Microsoft.Data.Sqlite;
using Sociallis.Totem.Api.Data;

namespace Sociallis.Totem.Api.Terminals;

public sealed record Entity(int Id, string Name, bool Active);

public sealed record Terminal(
    string Id,
    int EntityId,
    string Name,
    string? SitefHost,
    string? SitefStore,
    string? SitefTerminal,
    string? SitefOperator,
    bool Active);

public sealed class TerminalDirectory(TotemDatabase database)
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS entities (
            id INTEGER PRIMARY KEY,
            name TEXT NOT NULL,
            active INTEGER NOT NULL CHECK (active IN (0, 1))
        );

        CREATE TABLE IF NOT EXISTS terminals (
            id TEXT PRIMARY KEY NOT NULL,
            entity_id INTEGER NOT NULL REFERENCES entities(id),
            name TEXT NOT NULL,
            sitef_host TEXT,
            sitef_store TEXT,
            sitef_terminal TEXT,
            sitef_operator TEXT,
            active INTEGER NOT NULL CHECK (active IN (0, 1))
        );

        CREATE INDEX IF NOT EXISTS ix_terminals_entity ON terminals(entity_id);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_terminals_sitef_identity
            ON terminals(sitef_host COLLATE NOCASE, sitef_store COLLATE NOCASE, sitef_terminal COLLATE NOCASE)
            WHERE active = 1 AND sitef_host IS NOT NULL;
        """;

    public Terminal? Find(string id)
    {
        using var connection = database.Open();
        return Find(connection, null, id);
    }

    public Terminal? FindActive(string id)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        var terminal = Find(connection, transaction, id);
        if (terminal is { Active: true } && FindEntity(connection, transaction, terminal.EntityId) is { Active: true })
            return terminal;
        return null;
    }

    public Terminal? Find(SqliteConnection connection, SqliteTransaction? transaction, string id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, entity_id, name, sitef_host, sitef_store, sitef_terminal, sitef_operator, active
            FROM terminals WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadTerminal(reader) : null;
    }

    public Entity? FindEntity(int id)
    {
        using var connection = database.Open();
        return FindEntity(connection, null, id);
    }

    public Entity? FindEntity(SqliteConnection connection, SqliteTransaction? transaction, int id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id, name, active FROM entities WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadEntity(reader) : null;
    }

    public IReadOnlyList<Entity> ListEntities(bool includeInactive)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, name, active FROM entities
            WHERE active = 1 OR $include_inactive = 1 ORDER BY name COLLATE NOCASE, id;
            """;
        command.Parameters.AddWithValue("$include_inactive", includeInactive);
        using var reader = command.ExecuteReader();
        var entities = new List<Entity>();
        while (reader.Read())
            entities.Add(ReadEntity(reader));
        return entities;
    }

    public Entity SaveEntity(Entity entity)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO entities (id, name, active) VALUES ($id, $name, $active)
            ON CONFLICT(id) DO UPDATE SET name = excluded.name, active = excluded.active;
            """;
        command.Parameters.AddWithValue("$id", entity.Id);
        command.Parameters.AddWithValue("$name", entity.Name);
        command.Parameters.AddWithValue("$active", entity.Active);
        command.ExecuteNonQuery();
        return entity;
    }

    public IReadOnlyList<Terminal> ListTerminals()
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, entity_id, name, sitef_host, sitef_store, sitef_terminal, sitef_operator, active
            FROM terminals ORDER BY id;
            """;
        using var reader = command.ExecuteReader();
        var terminals = new List<Terminal>();
        while (reader.Read())
            terminals.Add(ReadTerminal(reader));
        return terminals;
    }

    public Terminal SaveTerminal(Terminal terminal)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var entity = FindEntity(connection, transaction, terminal.EntityId);
        if (entity is null)
            throw new ApiException(404, "entidade_nao_encontrada", "Entidade não encontrada.");
        if (terminal.Active && !entity.Active)
            throw new ApiException(409, "entidade_inativa", "A entidade precisa estar ativa para ativar o terminal.");

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO terminals (id, entity_id, name, sitef_host, sitef_store, sitef_terminal, sitef_operator, active)
            VALUES ($id, $entity_id, $name, $host, $store, $terminal, $operator, $active)
            ON CONFLICT(id) DO UPDATE SET
                entity_id = excluded.entity_id, name = excluded.name, sitef_host = excluded.sitef_host,
                sitef_store = excluded.sitef_store, sitef_terminal = excluded.sitef_terminal,
                sitef_operator = excluded.sitef_operator, active = excluded.active;
            """;
        command.Parameters.AddWithValue("$id", terminal.Id);
        command.Parameters.AddWithValue("$entity_id", terminal.EntityId);
        command.Parameters.AddWithValue("$name", terminal.Name);
        command.Parameters.AddWithValue("$host", (object?)terminal.SitefHost ?? DBNull.Value);
        command.Parameters.AddWithValue("$store", (object?)terminal.SitefStore ?? DBNull.Value);
        command.Parameters.AddWithValue("$terminal", (object?)terminal.SitefTerminal ?? DBNull.Value);
        command.Parameters.AddWithValue("$operator", (object?)terminal.SitefOperator ?? DBNull.Value);
        command.Parameters.AddWithValue("$active", terminal.Active);
        try
        {
            command.ExecuteNonQuery();
        }
        catch (SqliteException exception) when (exception.SqliteExtendedErrorCode == 2067)
        {
            throw new ApiException(409, "terminal_sitef_em_uso", "A identificação SiTef pertence a outro terminal ativo.");
        }

        transaction.Commit();
        return terminal;
    }

    public void SeedDemo()
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO entities (id, name, active) VALUES (1, 'Entidade de demonstração', 1)
            ON CONFLICT(id) DO NOTHING;

            INSERT INTO terminals (id, entity_id, name, sitef_host, sitef_store, sitef_terminal, sitef_operator, active)
            VALUES ('demo', 1, 'Totem de demonstração', '127.0.0.1', 'DEMO0001', 'DM000001', 'Operador demo', 1)
            ON CONFLICT(id) DO NOTHING;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static Entity ReadEntity(SqliteDataReader reader) =>
        new(reader.GetInt32(0), reader.GetString(1), reader.GetBoolean(2));

    private static Terminal ReadTerminal(SqliteDataReader reader) =>
        new(reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
            ReadNullableString(reader, 3), ReadNullableString(reader, 4), ReadNullableString(reader, 5),
            ReadNullableString(reader, 6), reader.GetBoolean(7));

    private static string? ReadNullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
