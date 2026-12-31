using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DevFest.Scheduling.Engine;

internal sealed class ScriptSetStore
{
    private readonly string connectionString;

    public ScriptSetStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS script_sets (
                name_key TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                sources TEXT NOT NULL
            )
            """;
        command.ExecuteNonQuery();
    }

    public void Seed(int version, IReadOnlyDictionary<string, Dictionary<string, string>> defaults)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        if ((long)command.ExecuteScalar()! < version)
        {
            foreach (var (name, sources) in defaults)
                Insert(connection, transaction, name, sources);
            command.CommandText = $"PRAGMA user_version = {version}";
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public string[] List()
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM script_sets";
        using var rows = command.ExecuteReader();
        var names = new List<string>();
        while (rows.Read())
            names.Add(rows.GetString(0));
        return names.OrderBy(name => name switch
        {
            "Всё пораньше" => 0,
            "Всё пораньше с выравниванием" => 1,
            "ABC" => 2,
            "Пооперационное выравнивание" => 3,
            _ => 4
        }).ThenBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public Dictionary<string, string>? Load(string name)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sources FROM script_sets WHERE name_key = $key";
        command.Parameters.AddWithValue("$key", Key(name));
        return command.ExecuteScalar() is string sources
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(sources)
            : null;
    }

    public bool Save(string name, Dictionary<string, string> sources)
    {
        using var connection = Open();
        return Insert(connection, null, name, sources);
    }

    private static bool Insert(SqliteConnection connection, SqliteTransaction? transaction,
        string name, Dictionary<string, string> sources)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO script_sets (name_key, name, sources) VALUES ($key, $name, $sources)
            ON CONFLICT(name_key) DO NOTHING
            """;
        command.Parameters.AddWithValue("$key", Key(name));
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$sources", JsonSerializer.Serialize(sources));
        return command.ExecuteNonQuery() == 1;
    }

    public bool Delete(string name)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM script_sets WHERE name_key = $key";
        command.Parameters.AddWithValue("$key", Key(name));
        return command.ExecuteNonQuery() == 1;
    }

    private static string Key(string name) => name.ToUpperInvariant();

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }
}
