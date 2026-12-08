using Microsoft.Data.Sqlite;

namespace Sociallis.Totem.Api.Data;

public sealed class TotemDatabase
{
    private readonly string connectionString;

    public TotemDatabase(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true,
            DefaultTimeout = 5
        }.ToString();
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public void Initialize(params string[] schema)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL;";
        command.ExecuteScalar();

        using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt64(command.ExecuteScalar());
        if (version > 1)
            throw new InvalidOperationException("O banco usa uma versão de esquema mais recente que a aplicação.");

        if (version == 0)
        {
            foreach (var statements in schema)
            {
                command.CommandText = statements;
                command.ExecuteNonQuery();
            }

            command.CommandText = "PRAGMA user_version = 1;";
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }
}
