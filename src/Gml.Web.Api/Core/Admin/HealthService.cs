using System.Diagnostics;
using System.Text.Json.Serialization;
using Gml.Web.Api.Core.Services;
using Gml.Models.User;
using GmlCore.Interfaces;

namespace Gml.Web.Api.Core.Admin;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CheckStatus
{
    Ok,
    Warning,
    Critical
}

public record HealthCheck(string Key, string Title, CheckStatus Status, string Value, string? Advice);

public record HealthReport(DateTime CheckedAt, double UptimeHours, string Version, List<HealthCheck> Checks);

public class AlertSettings
{
    public bool Enabled { get; set; }

    /// <summary>"discord" or "telegram".</summary>
    public string Kind { get; set; } = "discord";

    public string? DiscordWebhook { get; set; }
    public string? TelegramToken { get; set; }
    public string? TelegramChat { get; set; }
    public int MinFreeDiskPercent { get; set; } = 10;
    public int ErrorsPerHour { get; set; } = 20;
}

public class HealthService(
    AdminPaths paths,
    DatabaseBrowser browser,
    BackupService backups,
    ErrorReports errors,
    PanelStore store,
    IGmlManager gmlManager)
{
    private const string SettingsKey = "alerts";

    public AlertSettings GetAlertSettings() => store.GetSettings<AlertSettings>(SettingsKey);

    public void SetAlertSettings(AlertSettings settings) => store.SetSettings(SettingsKey, settings);

    public async Task<HealthReport> Report()
    {
        var settings = GetAlertSettings();
        var checks = new List<HealthCheck> { Disk(settings), Memory(), Backup() };

        var recent = await errors.CountSince(DateTime.UtcNow.AddHours(-1));
        var daily = await errors.CountSince(DateTime.UtcNow.AddDays(-1));
        checks.Add(new HealthCheck("errors", "Ошибки (без предупреждений)",
            recent >= settings.ErrorsPerHour ? CheckStatus.Critical : CheckStatus.Ok,
            $"за час: {recent}, за сутки: {daily}",
            recent >= settings.ErrorsPerHour ? "Всплеск ошибок: откройте раздел «Ошибки»." : null));

        checks.Add(Database());
        checks.Add(await Accounts());

        var process = Process.GetCurrentProcess();

        return new HealthReport(DateTime.UtcNow,
            Math.Round((DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalHours, 1),
            typeof(HealthService).Assembly.GetName().Version?.ToString() ?? "?", checks);
    }

    private HealthCheck Disk(AlertSettings settings)
    {
        var drive = new DriveInfo(OperatingSystem.IsWindows()
            ? Path.GetPathRoot(paths.InstallationDirectory)!
            : paths.InstallationDirectory);
        var percent = (int)(drive.AvailableFreeSpace * 100 / Math.Max(1, drive.TotalSize));
        var status = percent < settings.MinFreeDiskPercent ? CheckStatus.Critical
            : percent < settings.MinFreeDiskPercent * 2 ? CheckStatus.Warning
            : CheckStatus.Ok;

        return new HealthCheck("disk", "Свободное место на диске", status,
            $"{Size(drive.AvailableFreeSpace)} из {Size(drive.TotalSize)} ({percent}%)",
            status == CheckStatus.Ok ? null : "Удалите старые резервные копии и кэш сборки Docker.");
    }

    private static HealthCheck Memory()
    {
        long total = 0, available = 0;

        if (File.Exists("/proc/meminfo"))
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length < 2 || !long.TryParse(parts[1], out var kilobytes)) continue;
                if (parts[0] == "MemTotal:") total = kilobytes * 1024;
                if (parts[0] == "MemAvailable:") available = kilobytes * 1024;
            }
        }

        if (total == 0)
        {
            var info = GC.GetGCMemoryInfo();
            total = info.TotalAvailableMemoryBytes;
            available = total - info.MemoryLoadBytes;
        }

        var percent = (int)(available * 100 / Math.Max(1, total));

        return new HealthCheck("memory", "Свободная память сервера",
            percent < 7 ? CheckStatus.Critical : percent < 15 ? CheckStatus.Warning : CheckStatus.Ok,
            $"{Size(available)} из {Size(total)}",
            percent < 15 ? "Памяти мало: проверьте, что ещё запущено на сервере." : null);
    }

    private HealthCheck Backup()
    {
        var latest = backups.List().FirstOrDefault();
        var enabled = backups.GetSettings().Enabled;

        if (latest is null)
            return new HealthCheck("backup", "Резервная копия",
                enabled ? CheckStatus.Warning : CheckStatus.Critical, "копий нет",
                "Создайте копию в разделе «Резервные копии».");

        var age = DateTime.UtcNow - latest.CreatedAt;
        var status = age > TimeSpan.FromHours(50) ? CheckStatus.Critical
            : !enabled ? CheckStatus.Warning
            : CheckStatus.Ok;

        return new HealthCheck("backup", "Резервная копия", status,
            $"последняя {latest.CreatedAt:dd.MM HH:mm} UTC, {Size(latest.SizeBytes)}",
            status == CheckStatus.Ok ? null :
            enabled ? "Копии давно не создавались." : "Автоматические копии выключены.");
    }

    private HealthCheck Database()
    {
        var game = browser.Overview().FirstOrDefault(c => c.Id == AdminPaths.GameDatabase);

        if (game is null)
            return new HealthCheck("database", "База данных", CheckStatus.Critical, "не найдена", null);

        var bloated = game.ReclaimableBytes > 100 * 1024 * 1024 && game.ReclaimableBytes > game.SizeBytes / 2;

        return new HealthCheck("database", "База игроков и профилей",
            bloated ? CheckStatus.Warning : CheckStatus.Ok,
            $"{Size(game.SizeBytes)}, из них пустых {Size(game.ReclaimableBytes)}",
            bloated ? "Сожмите базу в разделе «База данных»." : null);
    }

    private async Task<HealthCheck> Accounts()
    {
        var linking = new AccountLinking((await gmlManager.Users.GetUsers()).OfType<AuthUser>());
        var groups = linking.GroupsByHwid(AccountLinking.AccountLimit + 1).Count;

        return new HealthCheck("accounts", $"Больше {AccountLinking.AccountLimit} учёток на одном компьютере",
            groups > 0 ? CheckStatus.Warning : CheckStatus.Ok, $"групп: {groups}",
            groups > 0 ? "См. «Игроки» → «Мультиаккаунты»." : null);
    }

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} ГБ",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.#} МБ",
        _ => $"{bytes / 1024d:0.#} КБ"
    };
}
