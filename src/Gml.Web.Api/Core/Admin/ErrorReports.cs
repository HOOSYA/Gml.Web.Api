using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Gml.Models.User;
using Gml.Web.Api.Core.Services;
using GmlCore.Interfaces;
using GmlCore.Interfaces.Enums;
using GmlCore.Interfaces.Launcher;
using GmlCore.Interfaces.Sentry;

namespace Gml.Web.Api.Core.Admin;

/// <param name="MatchedBy">"ник" is reported by the launcher, "IP" is only a guess.</param>
public record RelatedPlayer(string Name, string MatchedBy, bool IsBanned, int MachineAccounts, string? Hwid,
    string? System, DateTime? LastAuth);

public record ErrorEvent(string Id, DateTime Date, string? PcName, string? WindowsUser, string? Ip, string? Os,
    string? Runtime, string? Release, double? MemoryGb, Dictionary<string, string> Details,
    List<RelatedPlayer> Players);

public record ErrorGroup(string Key, string Source, string? Type, string? Message, ErrorDiagnosis Diagnosis,
    int Count, int Devices, DateTime FirstSeen, DateTime LastSeen, long Repeats = 0);

public record WatchedReport(ErrorEvent Event, string? Type, string? Message, string StackTrace,
    ErrorDiagnosis Diagnosis);

public record ErrorGroupDetails(ErrorGroup Group, string StackTrace, List<ErrorEvent> Events);

public record ServerEvent(DateTime Date, string Type, string Message, string? Details, ErrorDiagnosis? Diagnosis);

/// <summary>Reports of the launcher and of the server, grouped and explained.</summary>
public partial class ErrorReports(IGmlManager gmlManager, AdminPaths paths, ReportGate gate)
{
    private const int EventLimit = 100;

    [GeneratedRegex(@"'[^']*'|""[^""]*""|[0-9a-fA-F]{8,}|\d+|([A-Za-z]:)?[\\/][^\s:]+")]
    private static partial Regex Variable();

    public async Task<List<ErrorGroup>> Groups(int days)
    {
        var repeats = gate.Repeats();

        return (await Load(days))
            .Select(group => Summarize(group) with { Repeats = repeats.GetValueOrDefault(group.Key) })
            .OrderByDescending(c => c.Diagnosis.Severity)
            .ThenByDescending(c => c.LastSeen)
            .ToList();
    }

    public async Task<ErrorGroupDetails?> Details(string key, int days)
    {
        var bugs = (await Load(days)).FirstOrDefault(c => c.Key == key);

        if (bugs is null) return null;

        var users = (await gmlManager.Users.GetUsers()).OfType<AuthUser>().ToList();
        var linking = new AccountLinking(users);
        var events = bugs.Bugs
            .OrderByDescending(c => c.SendAt)
            .Take(EventLimit)
            .Select(bug => ToEvent(bug, users, linking))
            .ToList();

        return new ErrorGroupDetails(
            Summarize(bugs) with { Repeats = gate.Repeats().GetValueOrDefault(key) },
            Stack(bugs.Bugs.MaxBy(c => c.SendAt)!), events);
    }

    /// <summary>Reports of one watched player, newest first and complete.</summary>
    public async Task<List<WatchedReport>> Watched(string value)
    {
        var bugs = (await Load(ReportGate.WatchDays))
            .SelectMany(c => c.Bugs)
            .Where(c => c.Details is not null && c.Details.TryGetValue(ReportGate.WatchKey, out var watched) &&
                        string.Equals(watched, value, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.SendAt)
            .Take(EventLimit)
            .ToList();

        if (bugs.Count == 0) return [];

        var users = (await gmlManager.Users.GetUsers()).OfType<AuthUser>().ToList();
        var linking = new AccountLinking(users);

        return bugs.Select(bug => new WatchedReport(ToEvent(bug, users, linking), bug.Exceptions.First().Type,
            bug.Exceptions.First().ValueData, Stack(bug), Diagnose(bug))).ToList();
    }

    private static string Stack(IBugInfo bug) => string.Join(Environment.NewLine, Frames(bug).Reverse()
        .Select(c => c.File is null ? c.Function : $"{c.Function}  [{c.File}:{c.Line}]"));

    /// <summary>"Solved": the reports of one group are removed, the others stay.</summary>
    public async Task<int> Remove(string key, int days)
    {
        var bugs = (await Load(days)).FirstOrDefault(c => c.Key == key);

        if (bugs is null) return 0;

        gate.Forget(key);

        using var connection = AdminPaths.Open(paths.GameDatabasePath);

        return Delete(connection, bugs.Bugs.Select(c => c.Id));
    }

    public async Task<int> RemoveOlderThan(int days)
    {
        var border = DateTime.Now.AddDays(-Math.Max(0, days));
        var old = (await gmlManager.BugTracker.GetFilteredBugs(c => c.Date < border)).Select(c => c.Id).ToList();

        using var connection = AdminPaths.Open(paths.GameDatabasePath);

        return Delete(connection, old);
    }

    public List<ServerEvent> ServerEvents(int take)
    {
        return gmlManager.Notifications.History
            .OrderByDescending(c => c.Date)
            .Take(Math.Clamp(take, 1, 500))
            .Select(notification =>
            {
                var isProblem = notification.Type >= NotificationType.Warn ||
                                notification.Details?.Contains("Exception", StringComparison.Ordinal) == true;
                var diagnosis = isProblem
                    ? ErrorDiagnostics.Analyze(null, $"{notification.Message} {FirstLine(notification.Details)}",
                        [new ErrorFrame(notification.Details, null, 0)], true,
                        notification.Type == NotificationType.Warn ? "warning" : null)
                    : null;

                return new ServerEvent(notification.Date.UtcDateTime, notification.Type.ToString(),
                    notification.Message, notification.Details, diagnosis);
            })
            .ToList();
    }

    public async Task<int> CountSince(DateTime since)
    {
        var local = since.ToLocalTime();

        return (await gmlManager.BugTracker.GetFilteredBugs(c => c.Date >= local))
            .Count(c => c.Exceptions?.Any() == true && Diagnose(c).Severity >= ErrorSeverity.Error);
    }

    private static int Delete(Microsoft.Data.Sqlite.SqliteConnection connection, IEnumerable<string> ids)
    {
        var removed = 0;
        using var transaction = connection.BeginTransaction();

        foreach (var id in ids)
        {
            using var command = connection.Command("DELETE FROM BugItem WHERE LOWER(Guid) = LOWER(@id)", ("@id", id));
            command.Transaction = transaction;
            removed += command.ExecuteNonQuery();
        }

        transaction.Commit();

        return removed;
    }

    private async Task<List<BugGroup>> Load(int days)
    {
        var border = DateTime.Now.AddDays(-Math.Clamp(days, 1, 3650));

        return (await gmlManager.BugTracker.GetFilteredBugs(c => c.Date >= border))
            .Where(c => c.Exceptions?.Any() == true)
            .GroupBy(Key)
            .Select(c => new BugGroup(c.Key, c.ToList()))
            .ToList();
    }

    internal static string Key(IBugInfo bug)
    {
        var exception = bug.Exceptions.First();
        // Numbers, paths and quoted values differ between players and must not split one problem.
        var message = Variable().Replace(exception.ValueData ?? string.Empty, "#");
        var location = ErrorDiagnostics.Analyze(null, null, Frames(bug), bug.ProjectType == ProjectType.Backend)
            .Location;
        var source = $"{bug.ProjectType}|{exception.Type}|{message}|{location}";

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..20];
    }

    private static ErrorFrame[] Frames(IBugInfo bug) => bug.Exceptions
        .SelectMany(c => c.StackTrace ?? [])
        .Select(c => new ErrorFrame(c.Function, c.Filename, c.Lineno))
        // The launcher intake repeats every frame for each exception of the chain.
        .Distinct()
        .ToArray();

    private static ErrorDiagnosis Diagnose(IBugInfo bug)
    {
        // The first exception of a Sentry chain is the root cause.
        var exception = bug.Exceptions.First();

        return ErrorDiagnostics.Analyze(exception.Type, exception.ValueData, Frames(bug),
            bug.ProjectType == ProjectType.Backend, bug.Level);
    }

    private static ErrorGroup Summarize(BugGroup group)
    {
        var sample = group.Bugs.MaxBy(c => c.SendAt)!;
        var exception = sample.Exceptions.First();

        return new ErrorGroup(group.Key, sample.ProjectType == ProjectType.Backend ? "Сервер" : "Лаунчер",
            exception.Type, exception.ValueData, Diagnose(sample), group.Bugs.Count,
            group.Bugs.Select(c => c.PcName).Distinct().Count(),
            group.Bugs.Min(c => c.SendAt), group.Bugs.Max(c => c.SendAt));
    }

    private static ErrorEvent ToEvent(IBugInfo bug, List<AuthUser> users, AccountLinking linking)
    {
        var details = bug.Details ?? new Dictionary<string, string>();
        var fromServer = bug.ProjectType == ProjectType.Backend;
        var related = fromServer ? [] : Related(bug, details, users, linking);
        var memory = bug.MemoryInfo?.TotalAvailableMemoryBytes;

        return new ErrorEvent(bug.Id, bug.SendAt, bug.PcName, bug.Username, bug.IpAddress, bug.OsVersion,
            bug.OsIdentifier, bug.Release,
            memory > 0 ? Math.Round(memory.Value / 1024d / 1024d / 1024d, 1) : null, details, related);
    }

    private static List<RelatedPlayer> Related(IBugInfo bug, Dictionary<string, string> details,
        List<AuthUser> users, AccountLinking linking)
    {
        if (details.TryGetValue("player", out var nick))
        {
            var named = users.Where(c => string.Equals(c.Name, nick, StringComparison.OrdinalIgnoreCase)).ToList();

            if (named.Count > 0) return named.Select(c => Describe(c, "ник", linking)).ToList();
        }

        var ips = (bug.IpAddress ?? string.Empty)
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        return users
            .Where(user => user.AuthHistory.Any(c => c.Address is not null && ips.Contains(c.Address)))
            .Take(5)
            .Select(c => Describe(c, "IP", linking))
            .ToList();
    }

    private static RelatedPlayer Describe(AuthUser user, string matchedBy, AccountLinking linking)
    {
        var last = user.AuthHistory.OrderByDescending(c => c.Date).FirstOrDefault();

        return new RelatedPlayer(user.Name, matchedBy, user.IsBanned, linking.MachineAccountsCount(user.Uuid),
            user.AuthHistory.OrderByDescending(c => c.Date).Select(c => c.Hwid)
                .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)),
            last?.Device, last?.Date);
    }

    private static string? FirstLine(string? text) => text?.Split('\n').FirstOrDefault();

    private sealed record BugGroup(string Key, List<IBugInfo> Bugs);
}
