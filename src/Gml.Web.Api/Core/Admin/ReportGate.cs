using System.Text.RegularExpressions;
using Gml.Core.Launcher;
using Gml.Models.User;
using GmlCore.Interfaces;
using GmlCore.Interfaces.Sentry;

namespace Gml.Web.Api.Core.Admin;

public class ReportLimits
{
    public int MaxReports { get; set; } = 2000;
    public int Days { get; set; } = 14;
}

/// <param name="Value">Nickname, computer name, Windows account or IP address.</param>
public record WatchEntry(string Value, DateTime Until);

public class WatchList
{
    public List<WatchEntry> Items { get; set; } = [];
}

/// <summary>
///     Decides what of the launcher reports gets into the database. The game writes the same exception over and
///     over, so a repeat is only counted and a long text is cut. A watched player is the opposite: everything of
///     theirs is kept as it came.
/// </summary>
public partial class ReportGate(PanelStore store, AdminPaths paths, IGmlManager gmlManager)
{
    /// <summary>Mark of a report kept because of a watch. It has its own retention.</summary>
    public const string WatchKey = "_watch";

    public const string LogKey = "log.tail";
    public const int WatchMaxReports = 500;
    public const int WatchDays = 30;
    public const int DailyPerComputer = 50;
    private const int MessageLimit = 16_000;
    private const int FunctionLimit = 4_000;
    private const int FrameLimit = 100;
    private const int DetailLimit = 500;
    private const int LogLimit = 8_000;
    private const string WatchSettings = "watch";
    private const string LimitSettings = "report-limits";

    private readonly object _gate = new();

    // The game log may repeat the launch arguments, a session token must not be stored.
    [GeneratedRegex(@"(?i)(access_?token|password)([""']?\s*[,=:]?\s*[""']?)([A-Za-z0-9_\-\.]{6,})")]
    private static partial Regex Credential();

    public static string Redact(string value) => Credential().Replace(value, "$1$2***");

    public ReportLimits GetLimits() => store.GetSettings<ReportLimits>(LimitSettings);

    public ReportLimits SetLimits(ReportLimits limits)
    {
        limits.MaxReports = Math.Clamp(limits.MaxReports, 100, 20_000);
        limits.Days = Math.Clamp(limits.Days, 1, 90);
        store.SetSettings(LimitSettings, limits);

        return limits;
    }

    public List<WatchEntry> Watched() =>
        store.GetSettings<WatchList>(WatchSettings).Items.Where(c => c.Until > DateTime.UtcNow).ToList();

    public List<WatchEntry> Watch(string value, int hours)
    {
        var items = Without(value);
        items.Add(new WatchEntry(value.Trim(), DateTime.UtcNow.AddHours(Math.Clamp(hours, 1, 168))));
        store.SetSettings(WatchSettings, new WatchList { Items = items });

        return items;
    }

    public List<WatchEntry> Unwatch(string value)
    {
        var items = Without(value);
        store.SetSettings(WatchSettings, new WatchList { Items = items });

        return items;
    }

    private List<WatchEntry> Without(string value) =>
        Watched().Where(c => !Same(c.Value, value.Trim())).ToList();

    /// <summary>Stores the report, unless it adds nothing new.</summary>
    public async Task<bool> Receive(BugInfo bug)
    {
        bug.Details ??= new Dictionary<string, string>();
        // Only the server decides what is watched.
        bug.Details.Remove(WatchKey);
        Clean(bug);

        if (await MatchWatch(bug) is { } watched)
        {
            bug.Details[WatchKey] = watched;
            gmlManager.BugTracker.CaptureException(bug);

            return true;
        }

        Trim(bug);

        lock (_gate)
        {
            return StoreOnce(bug);
        }
    }

    /// <summary>Removes expired and excess reports. Returns how many.</summary>
    public int Purge()
    {
        var limits = GetLimits();
        var removed = 0;

        if (File.Exists(paths.GameDatabasePath))
        {
            using var connection = AdminPaths.Open(paths.GameDatabasePath);
            const string watched = "Value LIKE '%\"_watch\"%'";

            foreach (var (condition, days, max) in new[]
                     {
                         ($"NOT {watched}", limits.Days, limits.MaxReports),
                         (watched, WatchDays, WatchMaxReports)
                     })
            {
                // The core stores local time as ticks.
                removed += connection.Execute($"DELETE FROM BugItem WHERE {condition} AND Date < @border",
                    ("@border", DateTime.Now.AddDays(-days).Ticks));
                removed += connection.Execute(
                    $"DELETE FROM BugItem WHERE {condition} AND Id NOT IN " +
                    $"(SELECT Id FROM BugItem WHERE {condition} ORDER BY Id DESC LIMIT {max})");
            }
        }

        using var panel = store.Open();
        panel.Execute("DELETE FROM Repeats WHERE LastSeen < @date",
            ("@date", PanelStore.Stamp(DateTime.UtcNow.AddDays(-limits.Days))));

        return removed;
    }

    /// <summary>How many repeats of each error group were counted without being stored.</summary>
    public Dictionary<string, long> Repeats()
    {
        using var panel = store.Open();

        return panel.Rows("SELECT GroupKey, SUM(Skipped) AS Total FROM Repeats GROUP BY GroupKey")
            .ToDictionary(c => (string)c["GroupKey"]!, c => Convert.ToInt64(c["Total"]));
    }

    /// <summary>A solved problem is stored again when it comes back.</summary>
    public void Forget(string groupKey)
    {
        using var panel = store.Open();
        panel.Execute("DELETE FROM Repeats WHERE GroupKey = @key", ("@key", groupKey));
    }

    private bool StoreOnce(BugInfo bug)
    {
        var group = ErrorReports.Key(bug);
        var computer = $"{bug.PcName}|{bug.Username}";
        var fingerprint = $"{group}|{computer}";
        var now = DateTime.UtcNow;
        var dayAgo = PanelStore.Stamp(now.AddDays(-1));

        using var panel = store.Open();
        var row = panel.Rows("SELECT BugId, FirstSeen FROM Repeats WHERE Fingerprint = @id", ("@id", fingerprint))
            .FirstOrDefault();

        if (row is not null)
        {
            var first = PanelStore.Parse(row["FirstSeen"]);

            // Saving is asynchronous, a report accepted a moment ago may not be in the table yet.
            if (first > now.AddDays(-1) && (first > now.AddMinutes(-1) || IsStored((string)row["BugId"]!)))
            {
                panel.Execute("UPDATE Repeats SET Skipped = Skipped + 1, LastSeen = @now WHERE Fingerprint = @id",
                    ("@now", PanelStore.Stamp(now)), ("@id", fingerprint));

                return false;
            }
        }
        else if (panel.Scalar("SELECT COUNT(*) FROM Repeats WHERE Computer = @computer AND FirstSeen > @border",
                     ("@computer", computer), ("@border", dayAgo)) >= DailyPerComputer)
        {
            // Different texts every time must not fill the database either.
            return false;
        }

        gmlManager.BugTracker.CaptureException(bug);

        panel.Execute(
            "INSERT INTO Repeats(Fingerprint, GroupKey, Computer, BugId, FirstSeen, LastSeen, Skipped) " +
            "VALUES(@id, @group, @computer, @bug, @now, @now, 0) " +
            "ON CONFLICT(Fingerprint) DO UPDATE SET BugId = @bug, FirstSeen = @now, LastSeen = @now",
            ("@id", fingerprint), ("@group", group), ("@computer", computer), ("@bug", bug.Id),
            ("@now", PanelStore.Stamp(now)));

        return true;
    }

    private bool IsStored(string bugId)
    {
        using var connection = AdminPaths.Open(paths.GameDatabasePath);

        return connection.Scalar("SELECT COUNT(*) FROM BugItem WHERE LOWER(Guid) = LOWER(@id)", ("@id", bugId)) > 0;
    }

    private async Task<string?> MatchWatch(BugInfo bug)
    {
        var watched = Watched();

        if (watched.Count == 0) return null;

        var nick = bug.Details!.GetValueOrDefault("player");
        var addresses = (bug.IpAddress ?? string.Empty)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        var direct = watched.FirstOrDefault(c => Same(c.Value, nick) || Same(c.Value, bug.PcName) ||
                                                 Same(c.Value, bug.Username) || addresses.Contains(c.Value));

        if (direct is not null) return direct.Value;

        // An older launcher does not name the player: the addresses of their sign-ins are the only link.
        if (nick is not null || addresses.Length == 0) return null;

        var recent = DateTime.Now.AddDays(-30);

        foreach (var entry in watched)
        {
            if (await gmlManager.Users.GetUserByName(entry.Value) is AuthUser user &&
                user.AuthHistory.Any(c => c.Date > recent && c.Address is not null && addresses.Contains(c.Address)))
                return entry.Value;
        }

        return null;
    }

    private static bool Same(string value, string? other) =>
        string.Equals(value, other, StringComparison.OrdinalIgnoreCase);

    private static void Clean(BugInfo bug)
    {
        foreach (var exception in bug.Exceptions.OfType<ExceptionReport>())
            exception.ValueData = Redact(exception.ValueData ?? string.Empty);

        foreach (var (name, value) in bug.Details!.ToList()) bug.Details![name] = Redact(value);
    }

    private static void Trim(BugInfo bug)
    {
        bug.Exceptions = bug.Exceptions.Take(10).ToList();

        foreach (var exception in bug.Exceptions.OfType<ExceptionReport>())
        {
            exception.ValueData = Middle(exception.ValueData, MessageLimit);
            // The innermost frames come last and matter most.
            var frames = (exception.StackTrace ?? []).TakeLast(FrameLimit).ToList();

            foreach (var frame in frames.OfType<StackTrace>().Where(c => c.Function is not null))
                frame.Function = Middle(frame.Function, FunctionLimit);

            exception.StackTrace = frames;
        }

        foreach (var (name, value) in bug.Details!.ToList())
        {
            // The end of a log is where the failure is.
            bug.Details![name] = name == LogKey
                ? value.Length > LogLimit ? "…" + value[^LogLimit..] : value
                : value.Length > DetailLimit ? value[..DetailLimit] : value;
        }
    }

    /// <summary>Keeps the beginning and the end: Java puts the real cause at the bottom.</summary>
    private static string Middle(string text, int limit) =>
        text.Length <= limit
            ? text
            : $"{text[..(limit / 2)]}\n… вырезано {text.Length - limit} знаков …\n{text[^(limit / 2)..]}";
}
