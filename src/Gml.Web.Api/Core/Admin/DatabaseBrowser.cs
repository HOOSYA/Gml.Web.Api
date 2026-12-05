using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Gml.Web.Api.Core.Admin;

public record TableInfo(string Name, long Rows);

public record DatabaseInfo(string Id, string Title, long SizeBytes, long ReclaimableBytes, List<TableInfo> Tables);

public record TablePage(List<string> Columns, List<Dictionary<string, string?>> Rows, long Total);

/// <summary>Read only view of the databases. There is deliberately no way to run SQL or to edit a cell.</summary>
public partial class DatabaseBrowser(AdminPaths paths)
{
    public const string Mask = "••••••";
    private const int ValueLimit = 4000;

    // "Key" alone is the identifier column of the storage table, everything ending with Key is a credential.
    [GeneratedRegex("token|password|secret|salt|(?<=.)key$|storagelogin|webhook", RegexOptions.IgnoreCase)]
    private static partial Regex SecretName();

    [GeneratedRegex(@"(?i)([?&](?:token|key|secret|access_token|password)=)[^&""\s]+")]
    private static partial Regex SecretInUrl();

    public static bool IsSecret(string name) => SecretName().IsMatch(name);

    public List<DatabaseInfo> Overview()
    {
        var result = new List<DatabaseInfo>();

        foreach (var (id, title, path) in paths.Databases)
        {
            if (!File.Exists(path)) continue;

            using var connection = AdminPaths.Open(path, SqliteOpenMode.ReadOnly);
            var reclaimable = connection.Scalar("PRAGMA freelist_count") * connection.Scalar("PRAGMA page_size");
            var tables = TableNames(connection)
                .Select(name => new TableInfo(name, connection.Scalar($"SELECT COUNT(*) FROM \"{name}\"")))
                .ToList();

            result.Add(new DatabaseInfo(id, title, new FileInfo(path).Length, reclaimable, tables));
        }

        return result;
    }

    public TablePage? Read(string database, string table, string? find, int offset, int take)
    {
        var path = paths.Databases.FirstOrDefault(c => c.Id == database).Path;

        if (path is null || !File.Exists(path)) return null;

        using var connection = AdminPaths.Open(path, SqliteOpenMode.ReadOnly);

        // The name goes into the query text, so it has to be one of the existing tables.
        if (!TableNames(connection).Contains(table)) return null;

        var columns = connection.Rows($"PRAGMA table_info(\"{table}\")").Select(c => (string)c["name"]!).ToList();
        offset = Math.Max(0, offset);
        take = Math.Clamp(take, 1, 100);

        if (string.IsNullOrWhiteSpace(find))
        {
            var total = connection.Scalar($"SELECT COUNT(*) FROM \"{table}\"");
            var page = connection.Rows($"SELECT * FROM \"{table}\" LIMIT {take} OFFSET {offset}")
                .Select(row => Present(row, columns))
                .ToList();

            return new TablePage(columns, page, total);
        }

        // The search runs over what is shown, otherwise a hidden value could be guessed letter by letter.
        var matches = connection.Rows($"SELECT * FROM \"{table}\"")
            .Select(row => Present(row, columns))
            .Where(row => row.Values.Any(value => value?.Contains(find, StringComparison.OrdinalIgnoreCase) == true))
            .ToList();

        return new TablePage(columns, matches.Skip(offset).Take(take).ToList(), matches.Count);
    }

    /// <summary>Gives the free pages back to the disk. The caller makes a backup first.</summary>
    public (long Before, long After) Compact()
    {
        var before = new FileInfo(paths.GameDatabasePath).Length;

        using (var connection = AdminPaths.Open(paths.GameDatabasePath))
        {
            connection.Execute("VACUUM");
        }

        return (before, new FileInfo(paths.GameDatabasePath).Length);
    }

    private static List<string> TableNames(SqliteConnection connection) => connection
        .Rows("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name")
        .Select(c => (string)c["name"]!)
        .ToList();

    private static Dictionary<string, string?> Present(Dictionary<string, object?> row, List<string> columns)
    {
        var result = new Dictionary<string, string?>();
        var recordIsSecret = row.TryGetValue("Key", out var key) && key is string name && IsSecret(name);

        foreach (var column in columns)
        {
            var raw = row.GetValueOrDefault(column);
            var value = raw switch
            {
                null => null,
                byte[] bytes => $"<{bytes.Length} байт>",
                _ => Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture)
            };

            if (!string.IsNullOrEmpty(value))
            {
                if (IsSecret(column) || (recordIsSecret && column == "Value"))
                    value = Mask;
                else
                    value = MaskContent(value);

                if (value.Length > ValueLimit) value = value[..ValueLimit] + "… (обрезано)";
            }

            result[column] = value;
        }

        return result;
    }

    private static string MaskContent(string value)
    {
        var trimmed = value.TrimStart();

        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                var node = JsonNode.Parse(value);
                MaskNode(node);

                return SecretInUrl().Replace(
                    node?.ToJsonString(new JsonSerializerOptions
                    {
                        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                    }) ?? string.Empty, "$1" + Mask);
            }
            catch (JsonException)
            {
                // A value which only looks like JSON is shown as text.
            }
        }

        return SecretInUrl().Replace(value, "$1" + Mask);
    }

    private static void MaskNode(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject item:
                foreach (var (name, child) in item.ToList())
                {
                    if (IsSecret(name) && child is JsonValue)
                        item[name] = Mask;
                    else
                        MaskNode(child);
                }

                break;
            case JsonArray array:
                foreach (var child in array) MaskNode(child);
                break;
        }
    }
}
