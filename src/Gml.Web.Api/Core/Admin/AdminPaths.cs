using GmlCore.Interfaces;
using Microsoft.Data.Sqlite;

namespace Gml.Web.Api.Core.Admin;

/// <summary>Where the databases of this installation live.</summary>
public class AdminPaths
{
    public const string GameDatabase = "game";
    public const string PanelUsersDatabase = "users";
    public const string PanelDatabase = "panel";

    public AdminPaths(string installationDirectory, string panelUsersDatabase)
    {
        InstallationDirectory = Path.GetFullPath(installationDirectory);
        GameDatabasePath = Path.Combine(InstallationDirectory, "data.db");
        PanelDatabasePath = Path.Combine(InstallationDirectory, "panel.db");
        PanelUsersDatabasePath = Path.GetFullPath(panelUsersDatabase);
        BackupDirectory = Path.Combine(InstallationDirectory, "backups", "panel");
    }

    public AdminPaths(IGmlManager gmlManager, IConfiguration configuration) : this(
        gmlManager.LauncherInfo.InstallationDirectory,
        new SqliteConnectionStringBuilder(configuration.GetConnectionString("SQLite")).DataSource)
    {
    }

    public string InstallationDirectory { get; }
    public string GameDatabasePath { get; }
    public string PanelUsersDatabasePath { get; }
    public string PanelDatabasePath { get; }
    public string BackupDirectory { get; }

    public IEnumerable<(string Id, string Title, string Path)> Databases =>
    [
        (GameDatabase, "Игроки, профили, ошибки", GameDatabasePath),
        (PanelUsersDatabase, "Администраторы и настройки панели", PanelUsersDatabasePath),
        (PanelDatabase, "Журнал, корзина, настройки обслуживания", PanelDatabasePath)
    ];

    /// <summary>Pooling is off so that a database file is never held open between operations.</summary>
    public static SqliteConnection Open(string path, SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString());

        connection.Open();

        return connection;
    }
}

internal static class SqliteExtensions
{
    public static SqliteCommand Command(this SqliteConnection connection, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;

        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);

        return command;
    }

    public static int Execute(this SqliteConnection connection, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = connection.Command(sql, parameters);

        return command.ExecuteNonQuery();
    }

    public static long Scalar(this SqliteConnection connection, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = connection.Command(sql, parameters);

        return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
    }

    public static List<Dictionary<string, object?>> Rows(this SqliteConnection connection, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = connection.Command(sql, parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<Dictionary<string, object?>>();

        while (reader.Read())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);

            rows.Add(row);
        }

        return rows;
    }
}
