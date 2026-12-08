using System.Globalization;
using Microsoft.Data.Sqlite;
using Sociallis.Totem.Api.Data;
using Sociallis.Totem.Api.Terminals;

namespace Sociallis.Totem.Api.Content;

public sealed record Notice(long Id, string Titulo, string Descricao, DateTimeOffset AtualizadoEm);

public sealed record ScheduleSlot(int Posicao, DateTimeOffset AtualizadoEm);

internal sealed record ScheduleImage(byte[] Bytes, DateTimeOffset UpdatedAt);

internal sealed class ContentStore(TotemDatabase database, TerminalDirectory terminals)
{
    public IReadOnlyList<Notice> ListNotices(int entityId, bool forAdministration)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        RequireEntity(connection, transaction, entityId, forAdministration);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, title, description, updated_at FROM notices
            WHERE entity_id = $entity_id ORDER BY updated_at DESC, id DESC;
            """;
        command.Parameters.AddWithValue("$entity_id", entityId);
        using var reader = command.ExecuteReader();
        var notices = new List<Notice>();
        while (reader.Read())
            notices.Add(ReadNotice(reader));
        return notices;
    }

    public Notice GetNotice(int entityId, long noticeId, bool forAdministration)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        RequireEntity(connection, transaction, entityId, forAdministration);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT id, title, description, updated_at FROM notices
            WHERE entity_id = $entity_id AND id = $id;
            """;
        command.Parameters.AddWithValue("$entity_id", entityId);
        command.Parameters.AddWithValue("$id", noticeId);
        using var reader = command.ExecuteReader();
        if (reader.Read())
            return ReadNotice(reader);
        throw new ApiException(404, "aviso_nao_encontrado", "Aviso não encontrado.");
    }

    public Notice SaveNotice(int entityId, long? noticeId, string title, string description)
    {
        var now = DateTimeOffset.UtcNow;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        RequireEntity(connection, transaction, entityId, forAdministration: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = noticeId.HasValue
            ? """
                UPDATE notices SET title = $title, description = $description, updated_at = $updated_at
                WHERE entity_id = $entity_id AND id = $id RETURNING id;
                """
            : """
                INSERT INTO notices (entity_id, title, description, updated_at)
                VALUES ($entity_id, $title, $description, $updated_at) RETURNING id;
                """;
        command.Parameters.AddWithValue("$entity_id", entityId);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$description", description);
        command.Parameters.AddWithValue("$updated_at", now.ToString("O", CultureInfo.InvariantCulture));
        if (noticeId.HasValue)
            command.Parameters.AddWithValue("$id", noticeId.Value);

        long? savedId;
        try
        {
            savedId = command.ExecuteScalar() as long?;
        }
        catch (SqliteException exception) when (exception.SqliteExtendedErrorCode == 2067)
        {
            throw new ApiException(409, "titulo_de_aviso_em_uso", "Já existe um aviso com esse título para esta entidade.");
        }

        if (!savedId.HasValue)
            throw new ApiException(404, "aviso_nao_encontrado", "Aviso não encontrado.");
        transaction.Commit();
        return new Notice(savedId.Value, title, description, now);
    }

    public void DeleteNotice(int entityId, long noticeId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        RequireEntity(connection, transaction, entityId, forAdministration: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM notices WHERE entity_id = $entity_id AND id = $id;";
        command.Parameters.AddWithValue("$entity_id", entityId);
        command.Parameters.AddWithValue("$id", noticeId);
        if (command.ExecuteNonQuery() == 0)
            throw new ApiException(404, "aviso_nao_encontrado", "Aviso não encontrado.");
        transaction.Commit();
    }

    public IReadOnlyList<ScheduleSlot> ListSchedule(int entityId, bool forAdministration)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        RequireEntity(connection, transaction, entityId, forAdministration);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT slot, updated_at FROM schedule_images WHERE entity_id = $entity_id ORDER BY slot;
            """;
        command.Parameters.AddWithValue("$entity_id", entityId);
        using var reader = command.ExecuteReader();
        var slots = new List<ScheduleSlot>();
        while (reader.Read())
            slots.Add(new ScheduleSlot(reader.GetInt32(0), ReadDate(reader, 1)));
        return slots;
    }

    public ScheduleImage GetScheduleImage(int entityId, int slot, bool forAdministration)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        RequireEntity(connection, transaction, entityId, forAdministration);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT image, updated_at FROM schedule_images WHERE entity_id = $entity_id AND slot = $slot;
            """;
        command.Parameters.AddWithValue("$entity_id", entityId);
        command.Parameters.AddWithValue("$slot", slot);
        using var reader = command.ExecuteReader();
        if (reader.Read())
            return new ScheduleImage(reader.GetFieldValue<byte[]>(0), ReadDate(reader, 1));
        throw new ApiException(404, "programacao_nao_encontrada", "Imagem da programação não encontrada.");
    }

    public ScheduleSlot SaveScheduleImage(int entityId, int slot, byte[] image)
    {
        var now = DateTimeOffset.UtcNow;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        RequireEntity(connection, transaction, entityId, forAdministration: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO schedule_images (entity_id, slot, image, updated_at)
            VALUES ($entity_id, $slot, $image, $updated_at)
            ON CONFLICT(entity_id, slot) DO UPDATE SET image = excluded.image, updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$entity_id", entityId);
        command.Parameters.AddWithValue("$slot", slot);
        command.Parameters.Add("$image", SqliteType.Blob).Value = image;
        command.Parameters.AddWithValue("$updated_at", now.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
        transaction.Commit();
        return new ScheduleSlot(slot, now);
    }

    public void DeleteScheduleImage(int entityId, int slot)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        RequireEntity(connection, transaction, entityId, forAdministration: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM schedule_images WHERE entity_id = $entity_id AND slot = $slot;";
        command.Parameters.AddWithValue("$entity_id", entityId);
        command.Parameters.AddWithValue("$slot", slot);
        if (command.ExecuteNonQuery() == 0)
            throw new ApiException(404, "programacao_nao_encontrada", "Imagem da programação não encontrada.");
        transaction.Commit();
    }

    private void RequireEntity(SqliteConnection connection, SqliteTransaction transaction, int entityId, bool forAdministration)
    {
        var entity = terminals.FindEntity(connection, transaction, entityId);
        if (entity is null || (!entity.Active && !forAdministration))
            throw new ApiException(404, "entidade_nao_encontrada", "Entidade não encontrada.");
    }

    private static Notice ReadNotice(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), ReadDate(reader, 3));

    private static DateTimeOffset ReadDate(SqliteDataReader reader, int ordinal) =>
        DateTimeOffset.ParseExact(reader.GetString(ordinal), "O", CultureInfo.InvariantCulture);
}
