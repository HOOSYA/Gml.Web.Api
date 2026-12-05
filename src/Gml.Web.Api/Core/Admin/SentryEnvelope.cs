using Gml.Core.Launcher;
using GmlCore.Interfaces.Launcher;
using GmlCore.Interfaces.Sentry;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using MemoryInfo = Gml.Core.Launcher.MemoryInfo;

namespace Gml.Web.Api.Core.Admin;

/// <summary>
///     Reads the envelope a Sentry SDK sends: a header line, then pairs of "item header" and "payload". Any part of
///     an event may be missing. Everything about the device and the user is kept in <see cref="BugInfo.Details" />.
/// </summary>
public static class SentryEnvelope
{
    private const int DetailLimit = 80;
    // A watched player keeps everything, ordinary reports are cut later by ReportGate.
    private const int ValueLimit = 64 * 1024;

    private static readonly string[] IgnoredContexts = ["trace", "ThreadPool Info", "Dynamic Code", "Memory Info"];

    public static BugInfo? Parse(string content, string? clientAddress)
    {
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var payload = FindEvent(lines);

        if (payload is null) return null;

        var exceptions = ReadExceptions(payload);

        if (exceptions.Count == 0) return null;

        var contexts = payload["contexts"] as JObject;
        var user = payload["user"] as JObject;
        var address = (string?)user?["ip_address"];
        var memory = contexts?["Memory Info"];

        return new BugInfo
        {
            ProjectType = ProjectType.Launcher,
            PcName = (string?)payload["server_name"] ?? "Not found",
            Username = (string?)user?["username"] ?? "Not found",
            MemoryInfo = new MemoryInfo
            {
                AllocatedBytes = (long?)memory?["allocated_bytes"] ?? 0,
                HighMemoryLoadThresholdBytes = (long?)memory?["high_memory_load_threshold_bytes"] ?? 0,
                TotalAvailableMemoryBytes = (long?)memory?["total_available_memory_bytes"] ?? 0,
                Compacted = (bool?)memory?["compacted"] ?? false,
                Concurrent = (bool?)memory?["concurrent"] ?? false,
                PauseDurations = memory?["pause_durations"]?.ToObject<List<double>>() ?? []
            },
            Exceptions = exceptions,
            SendAt = (DateTime?)payload["timestamp"] ?? DateTime.UtcNow,
            IpAddress = address is null or "{{auto}}" ? clientAddress ?? "Not found" : address,
            OsVersion = (string?)contexts?["os"]?["raw_description"] ?? (string?)contexts?["os"]?["name"] ?? "Not found",
            OsIdentifier = (string?)contexts?["runtime"]?["raw_description"] ??
                           (string?)contexts?["runtime"]?["type"] ?? "Not found",
            Level = (string?)payload["level"],
            Release = (string?)payload["release"],
            Details = ReadDetails(payload, contexts)
        };
    }

    private static JObject? FindEvent(string[] lines)
    {
        for (var i = 0; i < lines.Length - 1; i++)
        {
            if (TryRead(lines[i]) is { } header && (string?)header["type"] == "event")
                return TryRead(lines[i + 1]);
        }

        // Without item headers the payload is the first line which carries an exception.
        return lines.Select(TryRead).FirstOrDefault(c => c?["exception"] is not null);
    }

    private static JObject? TryRead(string line)
    {
        if (!line.StartsWith('{')) return null;

        try
        {
            return JsonConvert.DeserializeObject<JObject>(line,
                new JsonSerializerSettings { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<IExceptionReport> ReadExceptions(JObject payload)
    {
        var values = payload["exception"]?["values"] as JArray ?? [];
        var result = values.OfType<JObject>().Select(value => (IExceptionReport)new ExceptionReport
        {
            Type = (string?)value["type"] ?? "Not Found",
            ValueData = (string?)value["value"] ?? "Not Found",
            Module = (string?)value["module"] ?? "Not Found",
            ThreadId = (int?)value["thread_id"] ?? 0,
            Id = (int?)value["id"] ?? 0,
            Crashed = (bool?)value["crashed"] ?? false,
            Current = (bool?)value["current"] ?? false,
            StackTrace = ReadFrames(value)
        }).ToList();

        // A message without an exception (SentrySdk.CaptureMessage) is still worth showing.
        var message = payload["logentry"]?["message"] ?? payload["message"]?["message"] ?? payload["message"];

        if (result.Count == 0 && message is JValue { Type: JTokenType.String } text)
        {
            result.Add(new ExceptionReport
            {
                Type = "Сообщение",
                ValueData = (string)text!,
                Module = (string?)payload["logger"] ?? "Not Found",
                StackTrace = []
            });
        }

        return result;
    }

    private static List<IStackTrace> ReadFrames(JObject value) =>
        (value["stacktrace"]?["frames"] as JArray ?? [])
        .OfType<JObject>()
        .Select(frame => (IStackTrace)new StackTrace
        {
            Filename = (string?)frame["filename"],
            Function = (string?)frame["function"],
            Lineno = (int?)frame["lineno"] ?? 0,
            Colno = (int?)frame["colno"] ?? 0,
            AbsPath = (string?)frame["abs_path"] ?? "Not Found",
            InApp = (bool?)frame["in_app"] ?? false,
            Package = (string?)frame["package"],
            InstructionAddr = (string?)frame["instruction_addr"],
            AddrMode = (string?)frame["addr_mode"],
            FunctionId = (string?)frame["function_id"]
        })
        .ToList();

    private static Dictionary<string, string> ReadDetails(JObject payload, JObject? contexts)
    {
        var details = new Dictionary<string, string>();

        // Tags and extra values are what the launcher attaches on purpose, they come first.
        foreach (var section in new[] { payload["tags"], payload["extra"] })
        {
            if (section is not JObject values) continue;

            foreach (var property in values.Properties()) Add(property.Name, property.Value);
        }

        if (contexts is not null)
        {
            foreach (var context in contexts.Properties())
            {
                if (IgnoredContexts.Contains(context.Name) || context.Value is not JObject values) continue;

                foreach (var property in values.Properties())
                {
                    if (property.Name is "type" or "raw_description") continue;

                    Add($"{context.Name}.{property.Name}", property.Value);
                }
            }
        }

        Add("environment", payload["environment"]);

        return details;

        void Add(string name, JToken? token)
        {
            if (token is null || token.Type == JTokenType.Null || details.Count >= DetailLimit) return;

            var value = token.Type == JTokenType.String ? (string)token! : token.ToString(Formatting.None);

            if (string.IsNullOrWhiteSpace(value)) return;

            details.TryAdd(name.Length > 100 ? name[..100] : name,
                value.Length > ValueLimit ? value[..ValueLimit] : value);
        }
    }
}
