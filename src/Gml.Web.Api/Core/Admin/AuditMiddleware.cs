using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gml.Web.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Gml.Web.Api.Core.Admin;

/// <summary>
///     Journal of everything administrators and applications change through the API, and of panel sign-ins.
///     Request bodies are kept only for operations on players: others may carry passwords and keys.
/// </summary>
public partial class AuditMiddleware(RequestDelegate next, ILogger<AuditMiddleware> logger)
{
    private const int BodyLimit = 4000;

    [GeneratedRegex("^/api/v1/(players/(remove|ban|pardon)|admin/players|admin/trash)", RegexOptions.IgnoreCase)]
    private static partial Regex WithBody();

    [GeneratedRegex("^/api/v1/(users/refresh|integrations/auth/(signin|checkToken))|^/api/v1/profiles/(details|info)$|^/api/v1/sentry/filter",
        RegexOptions.IgnoreCase)]
    private static partial Regex Skipped();

    private static readonly (string Pattern, string Title)[] Actions =
    [
        ("users/signin", "Вход в панель"),
        ("users/signup", "Создание администратора"),
        ("users/logout", "Выход из панели"),
        ("players/remove", "Удаление игроков"),
        ("players/ban", "Блокировка игроков"),
        ("players/pardon", "Разблокировка игроков"),
        ("admin/players/cleanup/preview", "Подбор игроков для очистки"),
        ("admin/players/cleanup", "Массовая очистка игроков"),
        ("admin/trash/restore", "Возврат игроков из корзины"),
        ("restore-players", "Возврат игроков из резервной копии"),
        ("admin/backups/settings", "Настройка резервных копий"),
        ("admin/backups", "Резервные копии"),
        ("admin/database/compact", "Сжатие базы"),
        ("admin/errors", "Очистка ошибок"),
        ("admin/alerts", "Настройка оповещений"),
        ("admin/watch", "Наблюдение за игроком"),
        ("admin/report-limits", "Настройка хранения ошибок"),
        ("sentry/clear", "Очистка всех ошибок"),
        ("profiles", "Профили"),
        ("servers", "Игровые серверы"),
        ("launcher", "Лаунчер"),
        ("integrations", "Интеграции"),
        ("plugins", "Модули"),
        ("settings", "Настройки"),
        ("roles", "Роли"),
        ("permissions", "Права"),
        ("applications", "Токены приложений"),
        ("users", "Администраторы")
    ];

    public async Task InvokeAsync(HttpContext context, PanelStore store, DatabaseContext database)
    {
        var request = context.Request;
        var path = request.Path.Value ?? string.Empty;
        var isSignIn = path.Equals("/api/v1/users/signin", StringComparison.OrdinalIgnoreCase);
        var isDownload = HttpMethods.IsGet(request.Method) &&
                         path.StartsWith("/api/v1/admin/backups/", StringComparison.OrdinalIgnoreCase);
        var changes = !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) &&
                      !HttpMethods.IsOptions(request.Method);

        if (!path.StartsWith("/api/v1/", StringComparison.OrdinalIgnoreCase) || !(changes || isDownload) ||
            Skipped().IsMatch(path) || !(isSignIn || context.User.Identity?.IsAuthenticated == true))
        {
            await next(context);
            return;
        }

        var details = request.QueryString.HasValue ? request.QueryString.Value : null;

        if (WithBody().IsMatch(path) && request.ContentLength is > 0)
            details = $"{details} {await ReadBody(request)}".Trim();

        // Who tried to sign in. Only the login is taken from the body, never the password.
        var login = isSignIn ? await SignInLogin(request) : null;

        var failed = true;

        try
        {
            await next(context);
            failed = false;
        }
        finally
        {
            try
            {
                var actor = isSignIn ? login ?? "—" : await Actor(context.User, database);
                var title = isDownload ? "Скачивание резервной копии" : Title(path);
                var ip = request.Headers["X-Real-IP"].FirstOrDefault() ??
                         context.Connection.RemoteIpAddress?.ToString();

                store.AddAudit(actor, title, request.Method, path,
                    failed ? StatusCodes.Status500InternalServerError : context.Response.StatusCode, ip, details);
            }
            catch (Exception exception)
            {
                // A full disk must not turn every action into an error.
                logger.LogError(exception, "Не удалось записать действие в журнал");
            }
        }
    }

    private static string Title(string path) =>
        Actions.FirstOrDefault(c => path.Contains(c.Pattern, StringComparison.OrdinalIgnoreCase)).Title ?? path;

    public static async Task<string> Actor(ClaimsPrincipal user, DatabaseContext database)
    {
        var application = user.FindFirst("app_name")?.Value;

        if (application is not null) return $"приложение: {application}";

        var name = user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;

        if (!string.IsNullOrWhiteSpace(name)) return name;

        var subject = user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user.FindFirst("sub")?.Value;

        if (int.TryParse(subject, out var id))
            return await database.Users.Where(c => c.Id == id).Select(c => c.Login).FirstOrDefaultAsync() ??
                   $"администратор №{id}";

        return subject ?? "неизвестно";
    }

    private static async Task<string?> SignInLogin(HttpRequest request)
    {
        if (request.ContentLength is not (> 0 and <= BodyLimit)) return null;

        try
        {
            using var document = JsonDocument.Parse(await ReadBody(request));

            var login = document.RootElement.EnumerateObject()
                .FirstOrDefault(c => c.Name.Equals("login", StringComparison.OrdinalIgnoreCase)).Value;

            if (login.ValueKind != JsonValueKind.String) return null;

            var value = login.GetString();

            return value is { Length: > 64 } ? value[..64] : value;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<string> ReadBody(HttpRequest request)
    {
        request.EnableBuffering();

        var buffer = new char[BodyLimit];
        using var reader = new StreamReader(request.Body, Encoding.UTF8, leaveOpen: true);
        var read = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
        request.Body.Position = 0;

        return new string(buffer, 0, read);
    }
}
