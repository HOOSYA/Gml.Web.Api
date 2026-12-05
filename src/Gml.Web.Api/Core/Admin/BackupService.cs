using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Gml.Web.Api.Core.Admin;

public record BackupInfo(string Name, string Kind, DateTime CreatedAt, long SizeBytes);

public class BackupSettings
{
    public bool Enabled { get; set; } = true;
    public int HourUtc { get; set; } = 1;
    public int Keep { get; set; } = 14;
}

/// <summary>
///     Consistent copies of the databases in one archive. Signing keys and game files are not included.
/// </summary>
public partial class BackupService(AdminPaths paths, PanelStore store)
{
    private const string SettingsKey = "backup";
    private const int ManualKeep = 20;

    private readonly SemaphoreSlim _gate = new(1, 1);

    [GeneratedRegex(@"^(\d{8}-\d{9})-([a-z-]+)\.zip$")]
    private static partial Regex NamePattern();

    public BackupSettings GetSettings() => store.GetSettings<BackupSettings>(SettingsKey);

    public BackupSettings SetSettings(BackupSettings settings)
    {
        settings.HourUtc = Math.Clamp(settings.HourUtc, 0, 23);
        settings.Keep = Math.Clamp(settings.Keep, 1, 90);
        store.SetSettings(SettingsKey, settings);

        return settings;
    }

    public List<BackupInfo> List()
    {
        if (!Directory.Exists(paths.BackupDirectory)) return [];

        return new DirectoryInfo(paths.BackupDirectory)
            .GetFiles("*.zip")
            .Select(file => (file, match: NamePattern().Match(file.Name)))
            .Where(c => c.match.Success)
            .Select(c => new BackupInfo(c.file.Name, c.match.Groups[2].Value,
                DateTime.ParseExact(c.match.Groups[1].Value, "yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal), c.file.Length))
            .OrderByDescending(c => c.CreatedAt)
            .ToList();
    }

    /// <summary>Path of an existing backup, or null for anything else (including path traversal).</summary>
    public string? Find(string name)
    {
        if (!NamePattern().IsMatch(name)) return null;

        var path = Path.Combine(paths.BackupDirectory, name);

        return File.Exists(path) ? path : null;
    }

    public async Task<BackupInfo> Create(string kind)
    {
        await _gate.WaitAsync();

        var temporary = Path.Combine(paths.BackupDirectory, $".work-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(temporary);

            foreach (var (id, _, source) in paths.Databases)
            {
                if (!File.Exists(source)) continue;

                Copy(source, Path.Combine(temporary, $"{id}.db"));
            }

            var name = $"{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{kind}.zip";
            var target = Path.Combine(paths.BackupDirectory, name);
            var archive = Path.Combine(temporary, "archive.tmp");

            using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.GetFiles(temporary, "*.db"))
                    zip.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.Optimal);
            }

            File.Move(archive, target);
            Restrict(target);
            Rotate(GetSettings().Keep);

            return List().First(c => c.Name == name);
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
            _gate.Release();
        }
    }

    public bool Delete(string name)
    {
        var path = Find(name);

        if (path is null) return false;

        File.Delete(path);

        return true;
    }

    /// <summary>Brings back players which are absent now. Existing records are never changed.</summary>
    public int? RestoreMissingPlayers(string name)
    {
        var path = Find(name);

        if (path is null) return null;

        var temporary = Path.Combine(paths.BackupDirectory, $".restore-{Guid.NewGuid():N}.db");

        try
        {
            using (var zip = ZipFile.OpenRead(path))
            {
                var entry = zip.GetEntry($"{AdminPaths.GameDatabase}.db");

                if (entry is null) return null;

                entry.ExtractToFile(temporary);
            }

            List<Dictionary<string, object?>> rows;

            using (var backup = AdminPaths.Open(temporary, SqliteOpenMode.ReadOnly))
            {
                rows = backup.Rows("SELECT * FROM UserStorageItem");
            }

            using var connection = AdminPaths.Open(paths.GameDatabasePath);

            return PlayerRows.Insert(connection, rows);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void Copy(string source, string target)
    {
        using (var connection = AdminPaths.Open(source))
        {
            connection.Execute("VACUUM INTO @target", ("@target", target));
        }

        using var copy = AdminPaths.Open(target, SqliteOpenMode.ReadOnly);
        using var check = copy.Command("PRAGMA quick_check");

        if (check.ExecuteScalar() as string != "ok")
            throw new InvalidDataException($"Копия базы {Path.GetFileName(source)} не прошла проверку целостности");
    }

    private void Rotate(int keep)
    {
        var all = List();
        var obsolete = all.Where(c => c.Kind == "auto").Skip(keep)
            .Concat(all.Where(c => c.Kind != "auto").Skip(ManualKeep));

        foreach (var backup in obsolete) Delete(backup.Name);
    }

    private static void Restrict(string path)
    {
        // The archive holds password hashes and tokens.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}

/// <summary>Rows of the player table of the core, moved around as they are.</summary>
internal static class PlayerRows
{
    private static readonly string[] Columns =
        ["Login", "Uuid", "TypeName", "Value", "AccessToken", "SkinGuid", "CloakGuid"];

    public static int Insert(SqliteConnection connection, IEnumerable<Dictionary<string, object?>> rows)
    {
        var inserted = 0;
        using var transaction = connection.BeginTransaction();

        foreach (var row in rows)
        {
            using var command = connection.Command(
                $"INSERT INTO UserStorageItem({string.Join(", ", Columns)}) " +
                $"SELECT {string.Join(", ", Columns.Select(c => "@" + c))} " +
                "WHERE NOT EXISTS(SELECT 1 FROM UserStorageItem WHERE LOWER(Login) = LOWER(@Login) " +
                "OR (@Uuid IS NOT NULL AND LOWER(Uuid) = LOWER(@Uuid)))",
                Columns.Select(c => ("@" + c, row.GetValueOrDefault(c))).ToArray());
            command.Transaction = transaction;
            inserted += command.ExecuteNonQuery();
        }

        transaction.Commit();

        return inserted;
    }
}
