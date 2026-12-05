using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GmlCore.Interfaces;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Sentry;

namespace Gml.WebApi.Tests;

/// <summary>The administrative endpoints against the real core and a real Sentry client.</summary>
public class AdminApiTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private WebApplicationFactory<Program> _anonymousFactory = null!;
    private HttpClient _admin = null!;
    private HttpClient _anonymous = null!;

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
        _anonymousFactory = new WebApplicationFactory<Program>();
        _anonymous = _anonymousFactory.CreateClient();
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        _admin.Dispose();
        _anonymous.Dispose();
        _factory.Dispose();
        _anonymousFactory.Dispose();
    }

    [TestCase("GET", "/api/v1/admin/database")]
    [TestCase("GET", "/api/v1/admin/database/game/UserStorageItem")]
    [TestCase("POST", "/api/v1/admin/database/compact")]
    [TestCase("GET", "/api/v1/admin/backups")]
    [TestCase("POST", "/api/v1/admin/backups")]
    [TestCase("GET", "/api/v1/admin/errors")]
    [TestCase("GET", "/api/v1/admin/audit")]
    [TestCase("GET", "/api/v1/admin/health")]
    [TestCase("GET", "/api/v1/admin/alerts")]
    [TestCase("GET", "/api/v1/admin/trash")]
    [TestCase("GET", "/api/v1/admin/watch")]
    [TestCase("GET", "/api/v1/admin/report-limits")]
    public async Task AdministrativeEndpointsNeedASignIn(string method, string url)
    {
        var response = await _anonymous.SendAsync(new HttpRequestMessage(new HttpMethod(method), url));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task EveryReadingEndpointAnswers()
    {
        foreach (var url in new[]
                 {
                     "/api/v1/admin/database", "/api/v1/admin/backups", "/api/v1/admin/errors",
                     "/api/v1/admin/errors/events", "/api/v1/admin/audit", "/api/v1/admin/health",
                     "/api/v1/admin/alerts", "/api/v1/admin/trash",
                     "/api/v1/admin/database/game/UserStorageItem"
                 })
        {
            var response = await _admin.GetAsync(url);

            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
                $"{url}: {await response.Content.ReadAsStringAsync()}");
        }
    }

    [Test]
    public async Task RemovedPlayerGoesToTheTrashAndComesBack()
    {
        var manager = _factory.Services.GetRequiredService<IGmlManager>();
        var name = $"trash{Guid.NewGuid():N}"[..16];
        var user = await manager.Users.GetAuthData(name, "password", "tests", "http",
            IPAddress.Loopback, null, "cpu-board-disk", false);

        var removed = await _admin.PostAsJsonAsync("/api/v1/players/remove", new[] { user.Uuid });
        Assert.That(removed.StatusCode, Is.EqualTo(HttpStatusCode.OK), await removed.Content.ReadAsStringAsync());
        Assert.That(await manager.Users.GetUserByName(name), Is.Null);

        var trash = await Data($"/api/v1/admin/trash?find={name}");
        var id = trash.GetProperty("items")[0].GetProperty("id").GetInt64();

        var restored = await _admin.PostAsJsonAsync("/api/v1/admin/trash/restore", new[] { id });
        Assert.That(restored.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await manager.Users.GetUserByName(name))?.Uuid, Is.EqualTo(user.Uuid));

        var journal = await Data($"/api/v1/admin/audit?find={user.Uuid}");
        Assert.That(journal.GetProperty("total").GetInt64(), Is.GreaterThanOrEqualTo(1));

        await _admin.PostAsJsonAsync("/api/v1/players/remove", new[] { user.Uuid });
    }

    [Test]
    public async Task JournalNamesWhoTriedToSignInButNeverThePassword()
    {
        var login = $"nobody{Guid.NewGuid():N}"[..20];

        await _anonymous.PostAsJsonAsync("/api/v1/users/signin", new { login, password = "Secret!Pass123" });

        var journal = await Data($"/api/v1/admin/audit?find={login}");
        Assert.Multiple(() =>
        {
            Assert.That(journal.GetProperty("total").GetInt64(), Is.GreaterThanOrEqualTo(1));
            Assert.That(journal.GetRawText(), Does.Contain(login));
            Assert.That(journal.GetRawText(), Does.Not.Contain("Secret!Pass123"));
        });
    }

    [Test]
    public async Task CleanupNeedsTheConfirmationOfThePreview()
    {
        var manager = _factory.Services.GetRequiredService<IGmlManager>();
        var name = $"clean{Guid.NewGuid():N}"[..16];
        await manager.Users.GetAuthData(name, "password", "tests", "http", IPAddress.Loopback, null, null, false);
        var criteria = new { players = new[] { name } };

        var empty = await _admin.PostAsJsonAsync("/api/v1/admin/players/cleanup/preview", new { });
        Assert.That(empty.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var preview = await Read(await _admin.PostAsJsonAsync("/api/v1/admin/players/cleanup/preview", criteria));
        Assert.That(preview.GetProperty("matched").GetInt32(), Is.EqualTo(1));

        var wrong = await _admin.PostAsJsonAsync("/api/v1/admin/players/cleanup",
            new { criteria, confirmation = "other" });
        Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That(await manager.Users.GetUserByName(name), Is.Not.Null);

        var done = await Read(await _admin.PostAsJsonAsync("/api/v1/admin/players/cleanup",
            new { criteria, confirmation = preview.GetProperty("confirmation").GetString() }));
        Assert.That(done.GetProperty("removed").GetInt32(), Is.EqualTo(1));
        Assert.That(await manager.Users.GetUserByName(name), Is.Null);

        var backup = done.GetProperty("backup").GetString()!;
        var restored = await Read(await _admin.PostAsync($"/api/v1/admin/backups/{backup}/restore-players", null));
        Assert.That(restored.GetProperty("restored").GetInt32(), Is.GreaterThanOrEqualTo(1));
        Assert.That(await manager.Users.GetUserByName(name), Is.Not.Null);
    }

    [Test]
    public async Task BackupCanBeCreatedDownloadedAndDeleted()
    {
        var created = await Read(await _admin.PostAsync("/api/v1/admin/backups", null));
        var name = created.GetProperty("name").GetString()!;

        var download = await _admin.GetAsync($"/api/v1/admin/backups/{name}");
        Assert.That(download.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/zip"));
        Assert.That((await download.Content.ReadAsByteArrayAsync()).Take(2), Is.EqualTo(new[] { (byte)'P', (byte)'K' }));

        Assert.That((await _admin.DeleteAsync($"/api/v1/admin/backups/{name}")).StatusCode,
            Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await _admin.GetAsync($"/api/v1/admin/backups/{name}")).StatusCode,
            Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task CompactKeepsTheData()
    {
        var before = await Data("/api/v1/admin/database/game/UserStorageItem");

        var response = await _admin.PostAsync("/api/v1/admin/database/compact", null);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        var after = await Data("/api/v1/admin/database/game/UserStorageItem");
        Assert.That(after.GetProperty("total").GetInt64(), Is.EqualTo(before.GetProperty("total").GetInt64()));
    }

    [Test]
    public async Task ReportOfARealSentryClientIsStoredExplainedAndRemovable()
    {
        var marker = $"report{Guid.NewGuid():N}";

        using (SentrySdk.Init(options =>
               {
                   options.Dsn = "http://key@localhost/1";
                   options.CreateHttpMessageHandler = () => _anonymousFactory.Server.CreateHandler();
                   options.SendDefaultPii = true;
                   options.Release = "launcher@9.9.9";
                   options.AutoSessionTracking = false;
               }))
        {
            SentrySdk.ConfigureScope(scope =>
            {
                scope.SetTag("player", marker);
                scope.SetExtra("ram.setting", 256);
            });

            try
            {
                throw new ArgumentOutOfRangeException("MinimumRamMb",
                    $"MinimumRamMb cannot be greater than MaximumRamMb {marker}");
            }
            catch (Exception exception)
            {
                SentrySdk.CaptureException(exception);
            }

            await SentrySdk.FlushAsync(TimeSpan.FromSeconds(15));
        }

        JsonElement? group = null;

        for (var attempt = 0; attempt < 50 && group is null; attempt++)
        {
            await Task.Delay(200);
            group = (await Data("/api/v1/admin/errors?days=1")).EnumerateArray()
                .Cast<JsonElement?>()
                .FirstOrDefault(c => c!.Value.GetProperty("message").GetString()!.Contains(marker));
        }

        Assert.That(group, Is.Not.Null, "the report did not arrive");
        var diagnosis = group!.Value.GetProperty("diagnosis");
        Assert.That(diagnosis.GetProperty("title").GetString(), Does.Contain("512"));

        var key = group.Value.GetProperty("key").GetString();
        var details = await Data($"/api/v1/admin/errors/{key}?days=1");
        var report = details.GetProperty("events")[0];
        Assert.That(report.GetProperty("release").GetString(), Is.EqualTo("launcher@9.9.9"));
        Assert.That(report.GetProperty("details").GetProperty("player").GetString(), Is.EqualTo(marker));
        Assert.That(report.GetProperty("details").GetProperty("ram.setting").GetString(), Is.EqualTo("256"));
        Assert.That(report.GetProperty("pcName").GetString(), Is.Not.Empty);
        Assert.That(details.GetProperty("stackTrace").GetString(), Does.Contain(nameof(AdminApiTests)));

        // The old page of the panel reads the same reports.
        var old = await _admin.PostAsJsonAsync("/api/v1/sentry/filter/list", new { projectType = 3 });
        Assert.That(old.StatusCode, Is.EqualTo(HttpStatusCode.OK), await old.Content.ReadAsStringAsync());

        Assert.That((await _admin.DeleteAsync($"/api/v1/admin/errors/{key}?days=1")).StatusCode,
            Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await _admin.GetAsync($"/api/v1/admin/errors/{key}?days=1")).StatusCode,
            Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task BrokenReportDoesNotFailTheServer()
    {
        var response = await _anonymous.PostAsync("/api/1/envelope",
            new StringContent("{\"a\":1}\nrubbish", Encoding.UTF8));

        Assert.That(response.IsSuccessStatusCode, Is.True);
    }

    [Test]
    public async Task SecondAdministratorCannotRegisterByHimself()
    {
        var id = Guid.NewGuid().ToString("N")[..10];
        object Account(string suffix) => new
        {
            login = $"adm{id}{suffix}", email = $"{id}{suffix}@example.com", password = "Qwerty123!x"
        };

        await _admin.PostAsJsonAsync("/api/v1/users/signup", Account("a"));
        var response = await _anonymous.PostAsJsonAsync("/api/v1/users/signup", Account("b"));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    private async Task<JsonElement> Data(string url) => await Read(await _admin.GetAsync(url));

    private static async Task<JsonElement> Read(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.IsSuccessStatusCode, Is.True, text);

        return JsonDocument.Parse(text).RootElement.GetProperty("data").Clone();
    }
}
