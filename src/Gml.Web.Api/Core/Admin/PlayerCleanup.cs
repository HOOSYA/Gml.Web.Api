using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Gml.Web.Api.Core.Admin;

public class CleanupCriteria
{
    /// <summary>No authorization for this many days.</summary>
    public int? InactiveDays { get; set; }

    /// <summary>No authorization ever carried a hardware id.</summary>
    public bool WithoutHwid { get; set; }

    /// <summary>The UUID is derived from the nickname: the site never gave this account its own.</summary>
    public bool OfflineUuid { get; set; }

    /// <summary>Explicit nicknames or UUIDs.</summary>
    public List<string>? Players { get; set; }

    public bool IncludeBanned { get; set; }

    public bool IsEmpty => InactiveDays is null or <= 0 && !WithoutHwid && !OfflineUuid &&
                           Players?.Any(c => !string.IsNullOrWhiteSpace(c)) != true;
}

public record PlayerSummary(string Name, string? Uuid, DateTime? LastAuth, int Authorizations, bool IsBanned,
    bool HasHwid, bool OfflineUuid);

public record CleanupPreview(int TotalPlayers, int Matched, List<PlayerSummary> Players, int SkippedBanned,
    int SkippedWhitelisted, int SkippedOnline, string Confirmation);

/// <summary>Bulk removal of players. Every removed record goes to the trash first and can be brought back.</summary>
public class PlayerCleanup(AdminPaths paths, PanelStore store)
{
    private const int PreviewLimit = 500;

    /// <param name="whitelisted">UUIDs mentioned in a profile white list: never removed.</param>
    /// <param name="isOnline">Whether the launcher of the player is connected right now.</param>
    public (CleanupPreview Preview, List<string> Logins) Find(CleanupCriteria criteria,
        ICollection<string> whitelisted, Func<string, bool> isOnline)
    {
        if (criteria.IsEmpty)
            throw new ArgumentException("Не задано ни одного условия отбора. Удаление всех игроков разом запрещено.");

        var wanted = criteria.Players?
            .Select(c => c.Trim())
            .Where(c => c.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var border = criteria.InactiveDays is > 0
            ? DateTime.UtcNow.AddDays(-criteria.InactiveDays.Value)
            : (DateTime?)null;
        var protectedUuids = whitelisted.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var all = ReadAll();
        var matched = new List<(string Login, PlayerSummary Player)>();
        int banned = 0, listed = 0, online = 0;

        foreach (var (login, player) in all)
        {
            if (wanted is { Count: > 0 } && !wanted.Contains(login) && !wanted.Contains(player.Name) &&
                (player.Uuid is null || !wanted.Contains(player.Uuid))) continue;
            if (border is not null && player.LastAuth >= border) continue;
            if (criteria.WithoutHwid && player.HasHwid) continue;
            if (criteria.OfflineUuid && !player.OfflineUuid) continue;

            if (player.Uuid is not null && protectedUuids.Contains(player.Uuid)) listed++;
            else if (player.IsBanned && !criteria.IncludeBanned) banned++;
            else if (isOnline(player.Name)) online++;
            else matched.Add((login, player));
        }

        var logins = matched.Select(c => c.Login).Order(StringComparer.Ordinal).ToList();
        var confirmation = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', logins))));
        var preview = new CleanupPreview(all.Count, matched.Count,
            matched.Select(c => c.Player).OrderBy(c => c.LastAuth).Take(PreviewLimit).ToList(),
            banned, listed, online, confirmation);

        return (preview, logins);
    }

    public int MoveToTrash(IEnumerable<string> logins, string actor, string reason)
    {
        using var game = AdminPaths.Open(paths.GameDatabasePath);
        using var panel = store.Open();
        var removed = 0;

        foreach (var login in logins)
        {
            var row = game.Rows("SELECT * FROM UserStorageItem WHERE Login = @login", ("@login", login))
                .FirstOrDefault();

            if (row is null) continue;

            // The copy is written before the original is removed.
            panel.Execute(
                "INSERT INTO Trash(DeletedAt, Actor, Login, Uuid, Row, Reason) " +
                "VALUES(@date, @actor, @login, @uuid, @row, @reason)",
                ("@date", PanelStore.Stamp(DateTime.UtcNow)), ("@actor", actor), ("@login", login),
                ("@uuid", row.GetValueOrDefault("Uuid")), ("@row", JsonSerializer.Serialize(row)),
                ("@reason", reason));

            removed += game.Execute("DELETE FROM UserStorageItem WHERE Login = @login", ("@login", login));
        }

        return removed;
    }

    public IEnumerable<string> LoginsByUuid(IEnumerable<string> uuids)
    {
        using var game = AdminPaths.Open(paths.GameDatabasePath);

        return uuids.SelectMany(uuid => game
                .Rows("SELECT Login FROM UserStorageItem WHERE LOWER(Uuid) = LOWER(@uuid)", ("@uuid", uuid))
                .Select(c => (string)c["Login"]!))
            .ToList();
    }

    public (long Total, List<TrashRecord> Items) Trash(string? find, int offset, int take)
    {
        using var panel = store.Open();
        const string filter = "WHERE @find = '' OR Login LIKE @like OR IFNULL(Uuid, '') LIKE @like";
        (string, object?)[] parameters = [("@find", find ?? string.Empty), ("@like", $"%{find}%")];

        var total = panel.Scalar($"SELECT COUNT(*) FROM Trash {filter}", parameters);
        var items = panel.Rows(
                $"SELECT Id, DeletedAt, Actor, Login, Uuid, Reason FROM Trash {filter} ORDER BY Id DESC " +
                $"LIMIT {Math.Clamp(take, 1, 200)} OFFSET {Math.Max(0, offset)}", parameters)
            .Select(c => new TrashRecord((long)c["Id"]!, PanelStore.Parse(c["DeletedAt"]), (string)c["Actor"]!,
                (string)c["Login"]!, c["Uuid"] as string, (string)c["Reason"]!))
            .ToList();

        return (total, items);
    }

    /// <summary>Returns players from the trash. A player who has registered again since keeps the new record.</summary>
    public (int Restored, int Skipped) Restore(IEnumerable<long> ids)
    {
        using var game = AdminPaths.Open(paths.GameDatabasePath);
        using var panel = store.Open();
        int restored = 0, skipped = 0;

        foreach (var id in ids)
        {
            var item = panel.Rows("SELECT Row FROM Trash WHERE Id = @id", ("@id", id)).FirstOrDefault();

            if (item is null) continue;

            var row = JsonSerializer.Deserialize<Dictionary<string, string?>>((string)item["Row"]!)!;
            var values = row.ToDictionary(c => c.Key, c => (object?)c.Value, StringComparer.OrdinalIgnoreCase);

            if (PlayerRows.Insert(game, [values]) == 1)
            {
                panel.Execute("DELETE FROM Trash WHERE Id = @id", ("@id", id));
                restored++;
            }
            else
            {
                skipped++;
            }
        }

        return (restored, skipped);
    }

    private List<(string Login, PlayerSummary Player)> ReadAll()
    {
        using var game = AdminPaths.Open(paths.GameDatabasePath);

        return game.Rows("SELECT Login, Uuid, Value FROM UserStorageItem")
            .Select(row => ((string)row["Login"]!,
                Summarize((string)row["Login"]!, row["Uuid"] as string, row["Value"] as string)))
            .ToList();
    }

    internal static PlayerSummary Summarize(string login, string? uuid, string? value)
    {
        var name = login;
        DateTime? lastAuth = null;
        var authorizations = 0;
        var isBanned = false;
        var hasHwid = false;

        if (!string.IsNullOrWhiteSpace(value))
        {
            using var document = JsonDocument.Parse(value);
            var root = document.RootElement;

            if (root.TryGetProperty("Name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String)
                name = nameValue.GetString()!;
            isBanned = IsTrue(root, "IsBanned") || IsTrue(root, "IsBannedPermanent");

            if (root.TryGetProperty("AuthHistory", out var history) && history.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in history.EnumerateArray())
                {
                    authorizations++;

                    if (entry.TryGetProperty("Date", out var date) && date.TryGetDateTime(out var parsed) &&
                        (lastAuth is null || parsed.ToUniversalTime() > lastAuth))
                        lastAuth = parsed.ToUniversalTime();

                    if (entry.TryGetProperty("Hwid", out var hwid) && hwid.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(hwid.GetString()))
                        hasHwid = true;
                }
            }
        }

        var offline = uuid is not null && (SameUuid(uuid, OfflineUuid(login)) || SameUuid(uuid, OfflineUuid(name)));

        return new PlayerSummary(name, uuid, lastAuth, authorizations, isBanned, hasHwid, offline);

        static bool IsTrue(JsonElement element, string property) =>
            element.TryGetProperty(property, out var flag) && flag.ValueKind == JsonValueKind.True;
    }

    /// <summary>The same derivation the core uses when the auth service returns no UUID.</summary>
    internal static string OfflineUuid(string name)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes($"OfflinePlayer:{name}"));
        hash[6] = (byte)((hash[6] & 0x0f) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);

        return Convert.ToHexString(hash);
    }

    private static bool SameUuid(string left, string right) =>
        string.Equals(left.Replace("-", ""), right.Replace("-", ""), StringComparison.OrdinalIgnoreCase);
}
