using System.Net;
using System.Security.Claims;
using Gml.Dto.Messages;
using Gml.Web.Api.Core.Hubs.Controllers;
using Gml.Web.Api.Data;
using GmlCore.Interfaces;

namespace Gml.Web.Api.Core.Admin;

public record CleanupRequest(CleanupCriteria Criteria, string Confirmation);

public record WatchRequest(string Value, int Hours);

public static class AdminEndpoints
{
    public static IServiceCollection AddAdminTools(this IServiceCollection services)
    {
        return services
            .AddSingleton(provider => new AdminPaths(provider.GetRequiredService<IGmlManager>(),
                provider.GetRequiredService<IConfiguration>()))
            .AddSingleton<PanelStore>()
            .AddSingleton<DatabaseBrowser>()
            .AddSingleton<BackupService>()
            .AddSingleton<PlayerCleanup>()
            .AddSingleton<ReportGate>()
            .AddSingleton<ErrorReports>()
            .AddSingleton<HealthService>()
            .AddSingleton<AlertSender>()
            .AddHostedService<MaintenanceService>();
    }

    /// <summary>Everything here is for administrators only: application tokens and other roles are refused.</summary>
    public static WebApplication MapAdminEndpoints(this WebApplication app)
    {
        var admin = app.MapGroup("/api/v1/admin")
            .WithTags("Administration")
            .RequireAuthorization(policy => policy.RequireRole("Admin"));

        // Databases
        admin.MapGet("/database", (DatabaseBrowser browser) => Ok(browser.Overview()));

        admin.MapGet("/database/{database}/{table}",
            (DatabaseBrowser browser, string database, string table, string? find, int? offset, int? take) =>
                browser.Read(database, table, find, offset ?? 0, take ?? 20) is { } page
                    ? Ok(page)
                    : Missing("Таблица не найдена"));

        admin.MapPost("/database/compact", async (DatabaseBrowser browser, BackupService backups) =>
        {
            await backups.Create("before-compact");
            var (before, after) = browser.Compact();

            return Ok(new { Before = before, After = after },
                $"База сжата: {HealthService.Size(before)} → {HealthService.Size(after)}");
        });

        // Players
        admin.MapPost("/players/cleanup/preview",
            async (CleanupCriteria criteria, PlayerCleanup cleanup, IGmlManager gmlManager,
                PlayersController players) =>
            {
                if (criteria.IsEmpty) return Bad("Задайте хотя бы одно условие отбора");

                return Ok((await Find(criteria, cleanup, gmlManager, players)).Preview);
            });

        admin.MapPost("/players/cleanup",
            async (CleanupRequest request, PlayerCleanup cleanup, IGmlManager gmlManager, PlayersController players,
                BackupService backups, HttpContext context, DatabaseContext database) =>
            {
                if (request.Criteria is null || request.Criteria.IsEmpty)
                    return Bad("Задайте хотя бы одно условие отбора");

                var (preview, logins) = await Find(request.Criteria, cleanup, gmlManager, players);

                if (preview.Confirmation != request.Confirmation)
                    return Results.Conflict(ResponseMessage.Create(
                        "Список игроков изменился после предпросмотра. Посмотрите его ещё раз.",
                        HttpStatusCode.Conflict));

                if (logins.Count == 0) return Bad("Удалять некого");

                var backup = await backups.Create("before-cleanup");
                var removed = cleanup.MoveToTrash(logins, await AuditMiddleware.Actor(context.User, database),
                    "массовая очистка");

                return Ok(new { Removed = removed, Backup = backup.Name }, $"Удалено игроков: {removed}");
            });

        // Trash
        admin.MapGet("/trash", (PlayerCleanup cleanup, string? find, int? offset, int? take) =>
        {
            var (total, items) = cleanup.Trash(find, offset ?? 0, take ?? 20);

            return Ok(new { Total = total, Items = items });
        });

        admin.MapPost("/trash/restore", (long[] ids, PlayerCleanup cleanup) =>
        {
            var (restored, skipped) = cleanup.Restore(ids);
            var note = skipped > 0 ? $", пропущено (уже есть в базе): {skipped}" : string.Empty;

            return Ok(new { Restored = restored, Skipped = skipped }, $"Возвращено игроков: {restored}{note}");
        });

        // Backups
        admin.MapGet("/backups", (BackupService backups) =>
            Ok(new { Items = backups.List(), Settings = backups.GetSettings() }));

        admin.MapPost("/backups", async (BackupService backups) =>
            Ok(await backups.Create("manual"), "Резервная копия создана"));

        admin.MapPut("/backups/settings", (BackupSettings settings, BackupService backups) =>
            Ok(backups.SetSettings(settings), "Настройки сохранены"));

        admin.MapGet("/backups/{name}", (string name, BackupService backups) =>
            backups.Find(name) is { } path
                ? Results.File(path, "application/zip", name)
                : Missing("Копия не найдена"));

        admin.MapDelete("/backups/{name}", (string name, BackupService backups) =>
            backups.Delete(name) ? Ok(name, "Копия удалена") : Missing("Копия не найдена"));

        admin.MapPost("/backups/{name}/restore-players", async (string name, BackupService backups) =>
        {
            if (backups.Find(name) is null) return Missing("Копия не найдена");

            await backups.Create("before-restore");

            return backups.RestoreMissingPlayers(name) is { } restored
                ? Ok(new { Restored = restored }, $"Возвращено отсутствовавших игроков: {restored}")
                : Bad("В копии нет базы игроков");
        });

        // Errors
        admin.MapGet("/errors", async (ErrorReports errors, int? days) => Ok(await errors.Groups(days ?? 30)));

        admin.MapGet("/errors/events", (ErrorReports errors, int? take) => Ok(errors.ServerEvents(take ?? 200)));

        admin.MapGet("/errors/{key}", async (string key, ErrorReports errors, int? days) =>
            await errors.Details(key, days ?? 30) is { } details ? Ok(details) : Missing("Ошибка не найдена"));

        admin.MapDelete("/errors/{key}", async (string key, ErrorReports errors, int? days) =>
        {
            var removed = await errors.Remove(key, days ?? 30);

            return removed > 0 ? Ok(removed, $"Удалено отчётов: {removed}") : Missing("Ошибка не найдена");
        });

        admin.MapDelete("/errors", async (int olderThanDays, ErrorReports errors) =>
        {
            var removed = await errors.RemoveOlderThan(olderThanDays);

            return Ok(removed, $"Удалено отчётов: {removed}");
        });

        // How much of the reports is kept, and players whose reports are kept completely
        admin.MapGet("/report-limits", (ReportGate gate) => Ok(gate.GetLimits()));

        admin.MapPut("/report-limits", (ReportLimits limits, ReportGate gate) =>
            Ok(gate.SetLimits(limits), "Настройки сохранены"));

        admin.MapGet("/watch", (ReportGate gate) => Ok(gate.Watched()));

        admin.MapPost("/watch", (WatchRequest request, ReportGate gate) =>
            string.IsNullOrWhiteSpace(request.Value) || request.Value.Length > 100
                ? Bad("Укажите ник, имя компьютера или IP")
                : Ok(gate.Watch(request.Value, request.Hours), "Наблюдение включено"));

        admin.MapDelete("/watch", (string value, ReportGate gate) =>
            Ok(gate.Unwatch(value), "Наблюдение выключено"));

        admin.MapGet("/watch/reports", async (string value, ErrorReports errors) =>
            Ok(await errors.Watched(value)));

        // Journal
        admin.MapGet("/audit", (PanelStore store, string? find, int? offset, int? take) =>
        {
            var (total, items) = store.GetAudit(find, offset ?? 0, take ?? 50);

            return Ok(new { Total = total, Items = items });
        });

        // Health and alerts
        admin.MapGet("/health", async (HealthService health) => Ok(await health.Report()));

        admin.MapGet("/alerts", (HealthService health) => Ok(Hidden(health.GetAlertSettings())));

        admin.MapPut("/alerts", (AlertSettings settings, HealthService health) =>
        {
            Reveal(settings, health.GetAlertSettings());

            if (settings.Enabled && AlertSender.Validate(settings) is { } error) return Bad(error);

            health.SetAlertSettings(settings);

            return Ok(Hidden(settings), "Настройки оповещений сохранены");
        });

        admin.MapPost("/alerts/test", async (HealthService health, AlertSender sender) =>
        {
            var settings = health.GetAlertSettings();

            if (AlertSender.Validate(settings) is { } error) return Bad(error);

            return await sender.Send(settings, "MAGCENT: проверка оповещений из панели.")
                ? Ok(true, "Сообщение отправлено")
                : Bad("Сервис не принял сообщение. Проверьте ссылку или токен и номер чата.");
        });

        return app;
    }

    private static async Task<(CleanupPreview Preview, List<string> Logins)> Find(CleanupCriteria criteria,
        PlayerCleanup cleanup, IGmlManager gmlManager, PlayersController players)
    {
        var whitelisted = (await gmlManager.Profiles.GetProfiles())
            .SelectMany(c => c.UserWhiteListGuid)
            .ToList();

        return cleanup.Find(criteria, whitelisted, name => players.GetLauncherConnection(name, out _));
    }

    // Saved secrets are not sent back to the browser: the mask means "keep what is stored".
    private static AlertSettings Hidden(AlertSettings settings)
    {
        if (!string.IsNullOrEmpty(settings.DiscordWebhook)) settings.DiscordWebhook = DatabaseBrowser.Mask;
        if (!string.IsNullOrEmpty(settings.TelegramToken)) settings.TelegramToken = DatabaseBrowser.Mask;

        return settings;
    }

    private static void Reveal(AlertSettings incoming, AlertSettings stored)
    {
        if (incoming.DiscordWebhook == DatabaseBrowser.Mask) incoming.DiscordWebhook = stored.DiscordWebhook;
        if (incoming.TelegramToken == DatabaseBrowser.Mask) incoming.TelegramToken = stored.TelegramToken;
    }

    private static IResult Ok<T>(T data, string message = "") =>
        Results.Ok(ResponseMessage.Create(data, message, HttpStatusCode.OK));

    private static IResult Bad(string message) =>
        Results.BadRequest(ResponseMessage.Create(message, HttpStatusCode.BadRequest));

    private static IResult Missing(string message) =>
        Results.NotFound(ResponseMessage.Create(message, HttpStatusCode.NotFound));
}
