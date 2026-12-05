using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Gml.Web.Api.Core.Admin;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ErrorSeverity
{
    /// <summary>Expected situations (cancel, closed connection): nothing to fix.</summary>
    Noise = 0,
    Warning = 1,
    Error = 2,
    Critical = 3
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ErrorSide
{
    Unknown,
    PlayerDevice,
    Network,
    Server,
    GameFiles,
    Auth,
    LauncherCode,
    ServerCode
}

public record ErrorDiagnosis(ErrorSeverity Severity, ErrorSide Side, string Title, string Explanation,
    string Action, string? Location, string? Component);

/// <param name="Function">Method name, or the whole text of a server stack trace.</param>
public record ErrorFrame(string? Function, string? File, int Line);

/// <summary>Turns an exception into an explanation: how serious, whose side, what to do, where in the code.</summary>
public static partial class ErrorDiagnostics
{
    private sealed record Rule(string Pattern, ErrorSeverity Severity, ErrorSide Side, string Title,
        string Explanation, string Action, bool FromServer = true, bool FromLauncher = true,
        bool CausedByPlayer = false)
    {
        public Regex Regex { get; } = new(Pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled,
            TimeSpan.FromSeconds(1));
    }

    // The first matching rule wins: specific ones come before general ones.
    private static readonly Rule[] Rules =
    [
        new("MinimumRamMb", ErrorSeverity.Warning, ErrorSide.PlayerDevice,
            "Игре выделено меньше 512 МБ памяти",
            "Лаунчер запросил запуск с памятью меньше минимальной.",
            "Игроку: в настройках лаунчера включить авто-память или поставить от 1 ГБ.",
            // The server throws it, but the wrong value comes from the settings of the player.
            CausedByPlayer: true),
        new("not enough space|No space left|ERROR_DISK_FULL|Недостаточно места", ErrorSeverity.Critical,
            ErrorSide.PlayerDevice, "Закончилось место на диске",
            "Файл не записался: на диске нет свободного места.",
            "Освободить место на диске. Если ошибка с сервера, проверить раздел «Состояние»."),
        new("OutOfMemoryException|Insufficient memory", ErrorSeverity.Error, ErrorSide.PlayerDevice,
            "Не хватило оперативной памяти", "Процессу не выделили память.",
            "Закрыть лишние программы, уменьшить память игры, проверить объём RAM в карточке устройства."),
        new("being used by another process|занят другим процессом", ErrorSeverity.Warning, ErrorSide.PlayerDevice,
            "Файл занят другой программой",
            "Файл открыт игрой, антивирусом или вторым экземпляром лаунчера.",
            "Закрыть игру и лишние копии лаунчера, повторить. Если на сервере — повторить публикацию позже."),
        new("UnauthorizedAccessException|Access to the path .* is denied|Отказано в доступе", ErrorSeverity.Error,
            ErrorSide.PlayerDevice, "Нет доступа к файлу или папке",
            "Система запретила читать или записывать файл: антивирус, защита папок или права.",
            "Добавить папку лаунчера в исключения антивируса, не ставить игру в Program Files."),
        new("InvalidDataException|ZipException|End of Central Directory|invalid zip|corrupt", ErrorSeverity.Error,
            ErrorSide.GameFiles, "Повреждён файл игры или архив",
            "Архив или файл скачан не полностью либо испорчен на диске.",
            "Нажать «Переустановить» на профиле. Если повторяется у многих — пересобрать профиль на сервере."),
        new("PerformanceCounter|ManagementException|Hardware\\.Info", ErrorSeverity.Warning,
            ErrorSide.PlayerDevice, "Не читаются сведения о компьютере",
            "Повреждены счётчики производительности или WMI Windows.",
            "Игроку: выполнить `lodctr /R` от администратора. На игру обычно не влияет."),
        new("Win32Exception.*(java|javaw)|(java|javaw).*(cannot find|не удается найти)", ErrorSeverity.Error,
            ErrorSide.PlayerDevice, "Не запускается Java",
            "Файл Java отсутствует или заблокирован, часто антивирусом.",
            "Добавить папку игры в исключения антивируса и переустановить профиль."),
        new("libGL|X11|Wayland|libICE|libSM|GLib|fontconfig", ErrorSeverity.Error, ErrorSide.PlayerDevice,
            "В Linux не хватает системной библиотеки", "Лаунчер не нашёл графическую библиотеку.",
            "Установить библиотеку, названную в тексте ошибки."),
        new("No such host|Name or service not known|HostNotFound|Неизвестный хост", ErrorSeverity.Warning,
            ErrorSide.Network, "Не находится адрес сервера (DNS)",
            "Компьютер не смог узнать адрес по доменному имени.",
            "Игроку: проверить интернет и DNS, отключить VPN. Массово — проверить домен."),
        new("SSL connection|AuthenticationException|certificate|RemoteCertificate", ErrorSeverity.Error,
            ErrorSide.Network, "Не устанавливается защищённое соединение",
            "Сертификат не принят: неверные часы, антивирус с проверкой HTTPS, прокси или сам сертификат.",
            "Проверить дату на компьютере и антивирус. Массово — проверить сертификат домена."),
        new(@"\b40[13]\b|Unauthorized|Forbidden", ErrorSeverity.Warning, ErrorSide.Auth, "Отказано в авторизации",
            "Сессия устарела, нет прав или неверный ключ интеграции.",
            "Игроку перезайти. Если с сервера — проверить ключи в «Интеграциях»."),
        new(@"(status ?code|HTTP)\D{0,20}\b50[0234]\b|Bad Gateway|Service Unavailable|Gateway Time-?out|Internal Server Error",
            ErrorSeverity.Error, ErrorSide.Server, "Сервер ответил ошибкой",
            "API или внешний сервис не смог обработать запрос.",
            "Проверить «Состояние» и ошибки с пометкой «сервер» за то же время."),
        new("HttpClient\\.Timeout|TimeoutException|timed out|превышено время ожидания", ErrorSeverity.Warning,
            ErrorSide.Network, "Превышено время ожидания ответа",
            "Ответ не пришёл вовремя: медленный интернет или перегруженный сервер.",
            "Разовые случаи не требуют действий. Много за час — проверить нагрузку сервера."),
        new("HttpRequestException|SocketException|WebException|WebSocketException|connection (was )?(refused|reset|aborted|closed)|Unable to read data|response ended prematurely",
            ErrorSeverity.Warning, ErrorSide.Network, "Обрыв связи",
            "Соединение не установилось или разорвалось.",
            "Разовые случаи не требуют действий. Много за час — проверить доступность сервера."),
        new("OperationCanceledException|TaskCanceledException|The operation was canceled", ErrorSeverity.Noise,
            ErrorSide.Unknown, "Действие отменено", "Операцию прервали: закрыли окно или нажали «Отмена».",
            "Ничего делать не нужно."),
        new("database is locked|SQLiteException|SqliteException", ErrorSeverity.Error, ErrorSide.Server,
            "Ошибка базы данных", "База занята или повреждена.",
            "Разовая — не страшно. Повторяется — сделать копию и проверить диск.", FromLauncher: false),
        new("JsonReaderException|JsonException|JsonSerializationException|Unexpected character encountered",
            ErrorSeverity.Error, ErrorSide.Server, "Ответ не удалось разобрать",
            "Пришли данные не того формата, чаще всего страница ошибки вместо ответа API.",
            "Проверить адрес API и совпадение версий лаунчера и сервера."),
        new("DirectoryNotFoundException|FileNotFoundException|Could not find (a part of the path|file)",
            ErrorSeverity.Error, ErrorSide.GameFiles, "Не найден файл или папка",
            "Нужного файла нет на диске: удалён, не скачался или убран антивирусом.",
            "Переустановить профиль. Если с сервера — восстановить профиль в панели.")
    ];

    [GeneratedRegex(@"at\s+(?<method>Gml\.[\w.<>`+\[\],|]+)\s*\(.*?\)(\s+in\s+(?<file>.+?):line\s+(?<line>\d+))?")]
    private static partial Regex ServerFrame();

    public static ErrorDiagnosis Analyze(string? type, string? message, IReadOnlyList<ErrorFrame> frames,
        bool fromServer, string? level = null)
    {
        var (location, component) = Locate(frames);
        var text = $"{type} {message} {string.Join(' ', frames.Select(c => c.Function))}";
        // The type and the message describe the failure better than the frames above it.
        var head = $"{type} {message}";

        var rule = Rules.FirstOrDefault(c => Applies(c) && c.Regex.IsMatch(head))
                   ?? Rules.FirstOrDefault(c => Applies(c) && c.Side == ErrorSide.PlayerDevice && c.Regex.IsMatch(text));

        ErrorDiagnosis result;

        if (rule is not null)
        {
            var side = rule.Side == ErrorSide.PlayerDevice && fromServer && !rule.CausedByPlayer
                ? ErrorSide.Server
                : rule.Side;
            result = new ErrorDiagnosis(rule.Severity, side, rule.Title, rule.Explanation, rule.Action, location,
                component);
        }
        else
        {
            var place = location is null ? "стек ниже" : location;
            result = new ErrorDiagnosis(ErrorSeverity.Error,
                fromServer ? ErrorSide.ServerCode : ErrorSide.LauncherCode,
                fromServer ? "Ошибка в коде сервера" : "Ошибка в коде лаунчера",
                $"Непредусмотренная ситуация ({ShortName(type)}). Готового объяснения для неё нет.",
                $"Передать разработчику вместе со стеком. Начать поиск здесь: {place}.", location, component);
        }

        return level?.ToLowerInvariant() switch
        {
            "fatal" when result.Severity != ErrorSeverity.Noise => result with { Severity = ErrorSeverity.Critical },
            "warning" or "info" when result.Severity > ErrorSeverity.Warning =>
                result with { Severity = ErrorSeverity.Warning },
            _ => result
        };

        bool Applies(Rule rule) => fromServer ? rule.FromServer : rule.FromLauncher;
    }

    public static string ShortName(string? type) =>
        string.IsNullOrWhiteSpace(type) ? "неизвестный тип" : type[(type.LastIndexOf('.') + 1)..];

    /// <summary>The innermost own method of the stack and the repository it lives in.</summary>
    private static (string? Location, string? Component) Locate(IReadOnlyList<ErrorFrame> frames)
    {
        // A server report carries the stack as one text, innermost line first.
        foreach (var frame in frames)
        {
            var match = ServerFrame().Match(frame.Function ?? string.Empty);

            if (match.Success)
                return (Format(match.Groups["method"].Value, match.Groups["file"].Value,
                        int.TryParse(match.Groups["line"].Value, out var line) ? line : 0),
                    ComponentOf(match.Groups["method"].Value, match.Groups["file"].Value));
        }

        // Sentry frames go from the outermost to the innermost.
        var own = frames.LastOrDefault(c => IsOwn(c.Function) || IsOwn(c.File));

        return own is null
            ? (null, null)
            : (Format(own.Function ?? "?", own.File, own.Line), ComponentOf(own.Function, own.File));

        static bool IsOwn(string? value) => value?.Contains("Gml.", StringComparison.Ordinal) == true;
    }

    private static string Format(string method, string? file, int line)
    {
        if (string.IsNullOrWhiteSpace(file)) return method;

        var name = file.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];

        return line > 0 ? $"{method} ({name}:{line})" : $"{method} ({name})";
    }

    private static string? ComponentOf(string? function, string? file)
    {
        var text = $"{function} {file}";

        if (text.Contains("Gml.Web.Api")) return "Gml.Web.Api (API панели)";
        if (text.Contains("Gml.Core")) return "Gml.Core (ядро сервера)";
        if (text.Contains("Gml.Launcher")) return "Gml.Launcher (лаунчер)";
        if (text.Contains("Gml.Client")) return "Gml.Client (клиентская библиотека лаунчера)";

        return null;
    }
}
