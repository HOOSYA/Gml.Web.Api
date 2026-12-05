using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Gml.Web.Api.Core.Admin;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Gml.WebApi.Tests;

/// <summary>What of the launcher reports gets into the database, against the real core storage.</summary>
public class ReportGateTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _admin = null!;

    [OneTimeSetUp]
    public void SetUp()
    {
        Environment.SetEnvironmentVariable("SECURITY_KEY", "jkuhbsfgvuk4gfikhn8i7wa34rkbqw23");
        Environment.SetEnvironmentVariable("PROJECT_NAME", "GmlServerTests");
        Environment.SetEnvironmentVariable("MARKET_ENDPOINT", "https://gml-market.recloud.tech");
        Environment.SetEnvironmentVariable("PROJECT_DESCRIPTION", "GmlServer Description");
        Environment.SetEnvironmentVariable("PROJECT_POLICYNAME", "GmlPolicy");
        Environment.SetEnvironmentVariable("PROJECT_PATH", "");
        Environment.SetEnvironmentVariable("SERVICE_TEXTURE_ENDPOINT", "http://gml-web-skins:8085");

        _factory = new GmlApiApplicationFactory();
        _admin = _factory.CreateClient();
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        _admin.Dispose();
        _factory.Dispose();
    }

    [Test]
    public async Task ARepeatIsCountedButNotStored()
    {
        var marker = Marker();

        for (var i = 0; i < 4; i++) await Send(marker, $"{marker} boom number {i}");
        await Send(marker, $"{marker} boom number 9", computer: "OTHER-PC");

        var group = await Group(marker, 2);

        Assert.Multiple(() =>
        {
            Assert.That(group.GetProperty("count").GetInt32(), Is.EqualTo(2), "one per computer");
            Assert.That(group.GetProperty("repeats").GetInt64(), Is.EqualTo(3));
        });
    }

    [Test]
    public async Task ALongReportIsCutButKeepsItsEndAndNoToken()
    {
        var marker = Marker();
        var message = $"{marker} start {new string('a', 40_000)} --accessToken eyJhbGciOi.secretpart Caused by: the end";

        await Send(marker, message, log: new string('b', 30_000) + " last line");

        var group = await Group(marker, 1);
        var stored = group.GetProperty("message").GetString()!;
        var details = await Data($"/api/v1/admin/errors/{group.GetProperty("key").GetString()}?days=1");
        var log = details.GetProperty("events")[0].GetProperty("details").GetProperty("log.tail").GetString()!;

        Assert.Multiple(() =>
        {
            Assert.That(stored.Length, Is.LessThan(17_000));
            Assert.That(stored, Does.Contain(marker).And.Contain("Caused by: the end"));
            Assert.That(stored, Does.Not.Contain("secretpart"));
            Assert.That(log.Length, Is.LessThan(8_100));
            Assert.That(log, Does.EndWith("last line"));
        });
    }

    [Test]
    public async Task AWatchedPlayerKeepsEverything()
    {
        var marker = Marker();
        await Read(await _admin.PostAsJsonAsync("/api/v1/admin/watch", new { value = marker, hours = 1 }));

        var message = $"{marker} {new string('c', 40_000)}";
        for (var i = 0; i < 3; i++) await Send(marker, message);

        var reports = new List<JsonElement>();

        for (var attempt = 0; attempt < 50 && reports.Count < 3; attempt++)
        {
            await Task.Delay(200);
            reports = (await Data($"/api/v1/admin/watch/reports?value={marker}")).EnumerateArray().ToList();
        }

        await Read(await _admin.DeleteAsync($"/api/v1/admin/watch?value={marker}"));

        Assert.Multiple(() =>
        {
            Assert.That(reports, Has.Count.EqualTo(3));
            Assert.That(reports[0].GetProperty("message").GetString(), Is.EqualTo(message));
            Assert.That(_factory.Services.GetRequiredService<ReportGate>().Watched().Select(c => c.Value),
                Does.Not.Contain(marker));
        });
    }

    [Test]
    public async Task OldAndExcessReportsAreRemovedButWatchedOnesLiveLonger()
    {
        var gate = _factory.Services.GetRequiredService<ReportGate>();
        var paths = _factory.Services.GetRequiredService<AdminPaths>();
        var marker = Marker();
        var watched = Marker();

        await Send(marker, $"{marker} to be aged");
        await Read(await _admin.PostAsJsonAsync("/api/v1/admin/watch", new { value = watched, hours = 1 }));
        await Send(watched, $"{watched} to be aged");
        await Group(marker, 1);
        await Group(watched, 1);
        gate.Unwatch(watched);

        using (var connection = AdminPaths.Open(paths.GameDatabasePath))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE BugItem SET Date = $date WHERE Value LIKE $one OR Value LIKE $two";
            command.Parameters.AddWithValue("$date", DateTime.Now.AddDays(-20).Ticks);
            command.Parameters.AddWithValue("$one", $"%{marker}%");
            command.Parameters.AddWithValue("$two", $"%{watched}%");
            Assert.That(command.ExecuteNonQuery(), Is.EqualTo(2));
        }

        gate.Purge();

        var left = (await Data("/api/v1/admin/errors?days=60")).GetRawText();
        Assert.Multiple(() =>
        {
            Assert.That(left, Does.Not.Contain(marker), "older than 14 days");
            Assert.That(left, Does.Contain(watched), "watched are kept for 30 days");
        });
    }

    // Grouping ignores numbers and hexadecimal ids, the marker has to survive it: letters g..v only.
    private static string Marker() => "gate" + new string(Guid.NewGuid().ToString("N")
        .Select(c => (char)('g' + Convert.ToInt32(c.ToString(), 16))).ToArray())[..16];

    private async Task Send(string player, string message, string? computer = null, string? log = null)
    {
        var report = JsonSerializer.Serialize(new
        {
            level = "error",
            server_name = computer ?? player,
            tags = new Dictionary<string, string> { ["player"] = player },
            extra = new Dictionary<string, string?> { ["log.tail"] = log },
            exception = new { values = new[] { new { type = "Gate.TestException", value = message } } }
        });
        var envelope = "{}\n{\"type\":\"event\"}\n" + report;

        var response = await _admin.PostAsync("/api/1/envelope", new StringContent(envelope, Encoding.UTF8));

        Assert.That(response.IsSuccessStatusCode, Is.True);
    }

    /// <summary>The group of the marker once it holds the expected number of reports.</summary>
    private async Task<JsonElement> Group(string marker, int count)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var found = (await Data("/api/v1/admin/errors?days=1")).EnumerateArray()
                .FirstOrDefault(c => c.GetProperty("message").GetString()!.Contains(marker));

            if (found.ValueKind == JsonValueKind.Object && found.GetProperty("count").GetInt32() >= count)
                return found;

            await Task.Delay(200);
        }

        Assert.Fail($"reports of {marker} did not arrive");

        return default;
    }

    private async Task<JsonElement> Data(string url) => await Read(await _admin.GetAsync(url));

    private static async Task<JsonElement> Read(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.IsSuccessStatusCode, Is.True, text);

        return JsonDocument.Parse(text).RootElement.GetProperty("data").Clone();
    }
}
