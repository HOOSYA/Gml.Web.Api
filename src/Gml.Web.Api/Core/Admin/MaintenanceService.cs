namespace Gml.Web.Api.Core.Admin;

/// <summary>Scheduled copies, removal of expired journal entries and alerts.</summary>
public class MaintenanceService(IServiceProvider services, ILogger<MaintenanceService> logger) : BackgroundService
{
    private const string StateKey = "alert-state";
    private static readonly TimeSpan Period = TimeSpan.FromMinutes(5);
    private const long CompactFrom = 100L * 1024 * 1024;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The server restores profiles right after the start, the first pass waits for that.
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);

            using var timer = new PeriodicTimer(Period);

            do
            {
                await Step("отчёты об ошибках", PurgeReports);
                await Step("резервная копия", Backup);
                await Step("очистка журнала", Purge);
                await Step("оповещения", Alert);
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
    }

    private async Task Step(string name, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Обслуживание: не выполнено действие \"{Name}\"", name);
        }
    }

    private async Task Backup()
    {
        var backups = services.GetRequiredService<BackupService>();

        if (IsBackupDue(backups.GetSettings(), backups.List(), DateTime.UtcNow))
        {
            await backups.Create("auto");
            Compact();
        }
    }

    /// <summary>Right after the daily copy: removed records leave empty pages which SQLite never returns.</summary>
    private void Compact()
    {
        var browser = services.GetRequiredService<DatabaseBrowser>();
        var empty = browser.Overview()
            .FirstOrDefault(c => c.Id == AdminPaths.GameDatabase)?.ReclaimableBytes ?? 0;

        if (empty <= CompactFrom) return;

        var (before, after) = browser.Compact();
        logger.LogInformation("База сжата: {Before} -> {After} байт", before, after);
    }

    /// <summary>One copy a day after the chosen hour, and one right away when there is none at all.</summary>
    public static bool IsBackupDue(BackupSettings settings, IReadOnlyCollection<BackupInfo> existing, DateTime now)
    {
        if (!settings.Enabled) return false;
        if (existing.Count == 0) return true;

        var scheduled = now.Date.AddHours(settings.HourUtc);

        if (now < scheduled) scheduled = scheduled.AddDays(-1);

        return !existing.Any(c => c.Kind == "auto" && c.CreatedAt >= scheduled);
    }

    private Task PurgeReports()
    {
        services.GetRequiredService<ReportGate>().Purge();

        return Task.CompletedTask;
    }

    private Task Purge()
    {
        services.GetRequiredService<PanelStore>().Purge(TimeSpan.FromDays(180), TimeSpan.FromDays(60));

        return Task.CompletedTask;
    }

    private async Task Alert()
    {
        var health = services.GetRequiredService<HealthService>();
        var settings = health.GetAlertSettings();

        if (!settings.Enabled) return;

        var store = services.GetRequiredService<PanelStore>();
        var previous = store.GetSettings<Dictionary<string, string>>(StateKey);
        var report = await health.Report();
        var (lines, state) = Changes(report.Checks, previous);

        // The state is remembered only after a successful delivery, otherwise the alert would be lost.
        if (lines.Count == 0 ||
            await services.GetRequiredService<AlertSender>()
                .Send(settings, "MAGCENT, сервер лаунчера:\n" + string.Join('\n', lines)))
            store.SetSettings(StateKey, state);
    }

    /// <summary>Only changes are reported: a lasting problem does not repeat every five minutes.</summary>
    public static (List<string> Lines, Dictionary<string, string> State) Changes(IEnumerable<HealthCheck> checks,
        IReadOnlyDictionary<string, string> previous)
    {
        var lines = new List<string>();
        var state = new Dictionary<string, string>();

        foreach (var check in checks)
        {
            // The number of linked groups matters, not only the fact: a new group is news.
            var current = check.Key == "accounts" ? check.Value : check.Status.ToString();
            state[check.Key] = current;
            var before = previous.GetValueOrDefault(check.Key);

            if (before == current) continue;

            if (check.Status != CheckStatus.Ok)
            {
                var mark = check.Status == CheckStatus.Critical ? "🔴" : "🟡";
                lines.Add($"{mark} {check.Title}: {check.Value}");
            }
            else if (before is not null && before != nameof(CheckStatus.Ok) && check.Key != "accounts")
            {
                lines.Add($"🟢 {check.Title}: снова в норме");
            }
        }

        return (lines, state);
    }
}
