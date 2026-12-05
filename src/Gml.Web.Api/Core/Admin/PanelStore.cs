using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Gml.Web.Api.Core.Admin;

public record AuditRecord(long Id, DateTime Date, string Actor, string Action, string Method, string Path,
    int Status, string? Ip, string? Details);

public record TrashRecord(long Id, DateTime DeletedAt, string Actor, string Login, string? Uuid, string Reason);

/// <summary>
///     Own database of the maintenance features (audit log, deleted players, settings). The databases of the
///     core and of the panel keep their schema, so an older version of the API starts on the same data.
/// </summary>
public class PanelStore
{
    private readonly AdminPaths _paths;
    private readonly object _initialization = new();
    private bool _initialized;

    public PanelStore(AdminPaths paths)
    {
        _paths = paths;
    }

    public SqliteConnection Open()
    {
        lock (_initialization)
        {
            if (!_initialized || !File.Exists(_paths.PanelDatabasePath))
            {
                Directory.CreateDirectory(_paths.InstallationDirectory);
                using var created = AdminPaths.Open(_paths.PanelDatabasePath, SqliteOpenMode.ReadWriteCreate);
                created.Execute(
                    """
                    CREATE TABLE IF NOT EXISTS Audit(Id INTEGER PRIMARY KEY AUTOINCREMENT, Date TEXT NOT NULL,
                        Actor TEXT NOT NULL, Action TEXT NOT NULL, Method TEXT NOT NULL, Path TEXT NOT NULL,
                        Status INTEGER NOT NULL, Ip TEXT, Details TEXT);
                    CREATE INDEX IF NOT EXISTS AuditDate ON Audit(Date);
                    CREATE TABLE IF NOT EXISTS Trash(Id INTEGER PRIMARY KEY AUTOINCREMENT, DeletedAt TEXT NOT NULL,
                        Actor TEXT NOT NULL, Login TEXT NOT NULL, Uuid TEXT, Row TEXT NOT NULL, Reason TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS Settings(Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS Repeats(Fingerprint TEXT PRIMARY KEY, GroupKey TEXT NOT NULL,
                        Computer TEXT NOT NULL, BugId TEXT NOT NULL, FirstSeen TEXT NOT NULL,
                        LastSeen TEXT NOT NULL, Skipped INTEGER NOT NULL);
                    """);
                _initialized = true;
            }
        }

        return AdminPaths.Open(_paths.PanelDatabasePath);
    }

    public static string Stamp(DateTime date) => date.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static DateTime Parse(object? value) =>
        DateTime.TryParse(value as string, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
            ? date
            : DateTime.MinValue;

    public T GetSettings<T>(string key) where T : new()
    {
        using var connection = Open();
        var row = connection.Rows("SELECT Value FROM Settings WHERE Key = @key", ("@key", key)).FirstOrDefault();

        return row?["Value"] is string json ? JsonSerializer.Deserialize<T>(json) ?? new T() : new T();
    }

    public void SetSettings<T>(string key, T value)
    {
        using var connection = Open();
        connection.Execute("INSERT OR REPLACE INTO Settings(Key, Value) VALUES(@key, @value)",
            ("@key", key), ("@value", JsonSerializer.Serialize(value)));
    }

    public void AddAudit(string actor, string action, string method, string path, int status, string? ip,
        string? details)
    {
        using var connection = Open();
        connection.Execute(
            "INSERT INTO Audit(Date, Actor, Action, Method, Path, Status, Ip, Details) " +
            "VALUES(@date, @actor, @action, @method, @path, @status, @ip, @details)",
            ("@date", Stamp(DateTime.UtcNow)), ("@actor", actor), ("@action", action), ("@method", method),
            ("@path", path), ("@status", status), ("@ip", ip), ("@details", details));
    }

    public (long Total, List<AuditRecord> Items) GetAudit(string? find, int offset, int take)
    {
        using var connection = Open();
        const string filter = "WHERE @find = '' OR Actor LIKE @like OR Action LIKE @like OR Path LIKE @like " +
                              "OR IFNULL(Details, '') LIKE @like";
        (string, object?)[] parameters = [("@find", find ?? string.Empty), ("@like", $"%{find}%")];

        var total = connection.Scalar($"SELECT COUNT(*) FROM Audit {filter}", parameters);
        var items = connection.Rows(
                $"SELECT * FROM Audit {filter} ORDER BY Id DESC LIMIT {Math.Clamp(take, 1, 200)} OFFSET {Math.Max(0, offset)}",
                parameters)
            .Select(row => new AuditRecord((long)row["Id"]!, Parse(row["Date"]), (string)row["Actor"]!,
                (string)row["Action"]!, (string)row["Method"]!, (string)row["Path"]!,
                Convert.ToInt32(row["Status"]), row["Ip"] as string, row["Details"] as string))
            .ToList();

        return (total, items);
    }

    public void Purge(TimeSpan auditAge, TimeSpan trashAge)
    {
        using var connection = Open();
        connection.Execute("DELETE FROM Audit WHERE Date < @date", ("@date", Stamp(DateTime.UtcNow - auditAge)));
        connection.Execute("DELETE FROM Trash WHERE DeletedAt < @date",
            ("@date", Stamp(DateTime.UtcNow - trashAge)));
    }
}
