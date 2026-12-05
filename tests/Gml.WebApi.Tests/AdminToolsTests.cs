using System.IO.Compression;
using System.Text.Json;
using Gml.Web.Api.Core.Admin;
using Microsoft.Data.Sqlite;

namespace Gml.WebApi.Tests;

public class AdminToolsTests
{
    private string _directory = null!;
    private AdminPaths _paths = null!;
    private PanelStore _store = null!;
    private PlayerCleanup _cleanup = null!;
    private BackupService _backups = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"gml-admin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _paths = new AdminPaths(_directory, Path.Combine(_directory, "users.db"));
        _store = new PanelStore(_paths);
        _cleanup = new PlayerCleanup(_paths, _store);
        _backups = new BackupService(_paths, _store);

        using var game = AdminPaths.Open(_paths.GameDatabasePath, SqliteOpenMode.ReadWriteCreate);
        Run(game, "CREATE TABLE UserStorageItem(Login varchar primary key not null, Uuid varchar, TypeName varchar, " +
                  "Value varchar, AccessToken varchar, SkinGuid varchar, CloakGuid varchar)");
        Run(game, "CREATE TABLE StorageItem(Key varchar primary key not null, TypeName varchar, Value varchar)");
        Run(game, "CREATE TABLE BugItem(Id integer primary key autoincrement, Guid varchar, Attachment varchar, " +
                  "Value varchar, ProjectType integer, Date bigint)");

        AddPlayer("active", Guid.NewGuid().ToString(), DateTime.UtcNow.AddDays(-1), "cpu-board-disk");
        AddPlayer("old", Guid.NewGuid().ToString(), DateTime.UtcNow.AddDays(-400), "cpu-board-disk");
        AddPlayer("oldBanned", Guid.NewGuid().ToString(), DateTime.UtcNow.AddDays(-400), "x-y-z", banned: true);
        AddPlayer("oldListed", "11111111-2222-3333-4444-555555555555", DateTime.UtcNow.AddDays(-400), "x-y-z");
        AddPlayer("fake", PlayerCleanup.OfflineUuid("fake"), DateTime.UtcNow.AddDays(-2), null);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_directory, true);

    [Test]
    public void CleanupWithoutCriteriaIsRefused()
    {
        Assert.Throws<ArgumentException>(() => Find(new CleanupCriteria()));
        Assert.Throws<ArgumentException>(() => Find(new CleanupCriteria { Players = [" "], IncludeBanned = true }));
    }

    [Test]
    public void CleanupProtectsBannedWhitelistedAndOnlinePlayers()
    {
        var (preview, logins) = Find(new CleanupCriteria { InactiveDays = 180 });

        Assert.That(logins, Is.EqualTo(new[] { "old" }));
        Assert.That(preview.SkippedBanned, Is.EqualTo(1));
        Assert.That(preview.SkippedWhitelisted, Is.EqualTo(1));
        Assert.That(preview.TotalPlayers, Is.EqualTo(5));

        var online = _cleanup.Find(new CleanupCriteria { InactiveDays = 180 }, [], name => name == "old");
        Assert.That(online.Logins, Does.Not.Contain("old"));
        Assert.That(online.Preview.SkippedOnline, Is.EqualTo(1));
    }

    [Test]
    public void CleanupCriteriaAreCombined()
    {
        Assert.That(Find(new CleanupCriteria { OfflineUuid = true }).Logins, Is.EqualTo(new[] { "fake" }));
        Assert.That(Find(new CleanupCriteria { WithoutHwid = true }).Logins, Is.EqualTo(new[] { "fake" }));
        Assert.That(Find(new CleanupCriteria { Players = ["OLD", "active"], InactiveDays = 180 }).Logins,
            Is.EqualTo(new[] { "old" }));
    }

    [Test]
    public void RemovedPlayerReturnsFromTheTrashUnchanged()
    {
        var before = PlayerValue("old");

        Assert.That(_cleanup.MoveToTrash(["old", "nobody"], "admin", "test"), Is.EqualTo(1));
        Assert.That(PlayerValue("old"), Is.Null);

        var (total, items) = _cleanup.Trash("ol", 0, 10);
        Assert.That(total, Is.EqualTo(1));

        Assert.That(_cleanup.Restore([items[0].Id]), Is.EqualTo((1, 0)));
        Assert.That(PlayerValue("old"), Is.EqualTo(before));
        Assert.That(_cleanup.Trash(null, 0, 10).Total, Is.Zero);
    }

    [Test]
    public void RestoreDoesNotOverwriteAPlayerWhoCameBack()
    {
        _cleanup.MoveToTrash(["old"], "admin", "test");
        AddPlayer("old", Guid.NewGuid().ToString(), DateTime.UtcNow, "new");
        var current = PlayerValue("old");

        var id = _cleanup.Trash(null, 0, 10).Items[0].Id;

        Assert.That(_cleanup.Restore([id]), Is.EqualTo((0, 1)));
        Assert.That(PlayerValue("old"), Is.EqualTo(current));
        Assert.That(_cleanup.Trash(null, 0, 10).Total, Is.EqualTo(1), "the record must stay in the trash");
    }

    [Test]
    public async Task BackupContainsDatabasesAndRestoresOnlyMissingPlayers()
    {
        var backup = await _backups.Create("manual");

        using (var zip = ZipFile.OpenRead(_backups.Find(backup.Name)!))
        {
            Assert.That(zip.Entries.Select(c => c.Name), Does.Contain("game.db"));
        }

        using (var game = AdminPaths.Open(_paths.GameDatabasePath))
        {
            Run(game, "DELETE FROM UserStorageItem WHERE Login = 'old'");
            Run(game, "UPDATE UserStorageItem SET Value = '{}' WHERE Login = 'active'");
        }

        Assert.That(_backups.RestoreMissingPlayers(backup.Name), Is.EqualTo(1));
        Assert.That(PlayerValue("old"), Is.Not.Null);
        Assert.That(PlayerValue("active"), Is.EqualTo("{}"), "an existing record must not be replaced");
        Assert.That(Directory.GetFileSystemEntries(_paths.BackupDirectory), Has.Length.EqualTo(1),
            "no working files are left behind");
    }

    [Test]
    public async Task BackupNamesCannotLeaveTheDirectory()
    {
        await _backups.Create("manual");

        Assert.That(_backups.Find("../data.db"), Is.Null);
        Assert.That(_backups.Find("..\\..\\panel.db"), Is.Null);
        Assert.That(_backups.Delete("/etc/passwd"), Is.False);
    }

    [Test]
    public async Task OldAutomaticBackupsAreRotatedAndManualOnesKept()
    {
        _backups.SetSettings(new BackupSettings { Keep = 2 });
        await _backups.Create("manual");

        for (var i = 0; i < 4; i++)
        {
            await _backups.Create("auto");
            await Task.Delay(5);
        }

        Assert.That(_backups.List().Count(c => c.Kind == "auto"), Is.EqualTo(2));
        Assert.That(_backups.List().Count(c => c.Kind == "manual"), Is.EqualTo(1));
    }

    [Test]
    public void BackupIsDueOnceADayAfterTheChosenHour()
    {
        var settings = new BackupSettings { HourUtc = 3 };
        var now = new DateTime(2026, 5, 10, 4, 0, 0, DateTimeKind.Utc);
        BackupInfo Auto(DateTime date) => new("n", "auto", date, 1);

        Assert.That(MaintenanceService.IsBackupDue(settings, [], now), Is.True);
        Assert.That(MaintenanceService.IsBackupDue(settings, [Auto(now.AddMinutes(-30))], now), Is.False);
        Assert.That(MaintenanceService.IsBackupDue(settings, [Auto(now.AddHours(-24))], now), Is.True);
        // Before the hour, yesterday's copy is still the current one.
        Assert.That(MaintenanceService.IsBackupDue(settings, [Auto(now.AddHours(-23))], now.AddHours(-2)), Is.False);
        settings.Enabled = false;
        Assert.That(MaintenanceService.IsBackupDue(settings, [], now), Is.False);
    }

    [Test]
    public void BrowserHidesSecretsAndCannotBeSearchedForThem()
    {
        using (var game = AdminPaths.Open(_paths.GameDatabasePath))
        {
            Run(game, "UPDATE UserStorageItem SET AccessToken = 'super-secret-1' WHERE Login = 'active'");
            Run(game, "INSERT INTO StorageItem VALUES('VkKey', 'string', '\"super-secret-2\"')");
            Run(game, "INSERT INTO StorageItem VALUES('Settings1', 'x', " +
                      "'{\"StoragePassword\":\"super-secret-3\",\"Name\":\"ok\",\"Url\":\"https://a/?token=super-secret-4\"}')");
        }

        var browser = new DatabaseBrowser(_paths);
        var players = browser.Read("game", "UserStorageItem", null, 0, 100)!;
        var storage = browser.Read("game", "StorageItem", null, 0, 100)!;
        var shown = JsonSerializer.Serialize(new { players.Rows, Storage = storage.Rows });

        Assert.That(shown, Does.Not.Contain("super-secret"));
        Assert.That(shown, Does.Contain("ok"));
        Assert.That(browser.Read("game", "StorageItem", "super-secret", 0, 100)!.Total, Is.Zero);
        Assert.That(browser.Read("game", "StorageItem", "VkKey", 0, 100)!.Total, Is.EqualTo(1));
    }

    [Test]
    public void BrowserReadsOnlyExistingTables()
    {
        var browser = new DatabaseBrowser(_paths);

        Assert.That(browser.Read("game", "StorageItem\"; DROP TABLE UserStorageItem; --", null, 0, 10), Is.Null);
        Assert.That(browser.Read("nothing", "StorageItem", null, 0, 10), Is.Null);
        Assert.That(browser.Overview().Single(c => c.Id == "game").Tables.Single(c => c.Name == "UserStorageItem").Rows,
            Is.EqualTo(5));
    }

    [Test]
    public void AlertsReportOnlyChanges()
    {
        var bad = new HealthCheck("disk", "Диск", CheckStatus.Critical, "1%", null);
        var good = bad with { Status = CheckStatus.Ok, Value = "50%" };

        var first = MaintenanceService.Changes([bad], new Dictionary<string, string>());
        Assert.That(first.Lines, Has.Count.EqualTo(1));
        Assert.That(MaintenanceService.Changes([bad], first.State).Lines, Is.Empty);
        Assert.That(MaintenanceService.Changes([good], first.State).Lines.Single(), Does.Contain("в норме"));
        Assert.That(MaintenanceService.Changes([good], new Dictionary<string, string>()).Lines, Is.Empty);
    }

    [TestCase("https://discord.com/api/webhooks/123/abc-DEF_1", true)]
    [TestCase("http://discord.com/api/webhooks/123/abc", false)]
    [TestCase("https://discord.com.evil.example/api/webhooks/123/abc", false)]
    [TestCase("http://127.0.0.1:8082/api/v1/sentry/clear", false)]
    public void AlertsGoOnlyToKnownServices(string url, bool allowed)
    {
        var error = AlertSender.Validate(new AlertSettings { Kind = "discord", DiscordWebhook = url });

        Assert.That(error is null, Is.EqualTo(allowed));
    }

    [TestCase("System.ArgumentOutOfRangeException", "MinimumRamMb cannot be greater than MaximumRamMb", false,
        ErrorSeverity.Warning, ErrorSide.PlayerDevice)]
    [TestCase("System.ArgumentOutOfRangeException", "MinimumRamMb cannot be greater than MaximumRamMb", true,
        ErrorSeverity.Warning, ErrorSide.PlayerDevice)]
    [TestCase("System.Threading.Tasks.TaskCanceledException", "The operation was canceled.", false,
        ErrorSeverity.Noise, ErrorSide.Unknown)]
    [TestCase("System.Threading.Tasks.TaskCanceledException", "HttpClient.Timeout of 100 seconds elapsing", false,
        ErrorSeverity.Warning, ErrorSide.Network)]
    [TestCase("System.IO.IOException", "No space left on device", true, ErrorSeverity.Critical, ErrorSide.Server)]
    [TestCase("System.NullReferenceException", "Object reference not set", false, ErrorSeverity.Error,
        ErrorSide.LauncherCode)]
    [TestCase("System.NullReferenceException", "Object reference not set", true, ErrorSeverity.Error,
        ErrorSide.ServerCode)]
    [TestCase("System.Exception", "Actual value was 512", false, ErrorSeverity.Error, ErrorSide.LauncherCode)]
    public void KnownErrorsAreExplained(string type, string message, bool server, ErrorSeverity severity,
        ErrorSide side)
    {
        var diagnosis = ErrorDiagnostics.Analyze(type, message, [], server);

        Assert.That((diagnosis.Severity, diagnosis.Side), Is.EqualTo((severity, side)));
        Assert.That(diagnosis.Title, Is.Not.Empty);
        Assert.That(diagnosis.Action, Is.Not.Empty);
    }

    [Test]
    public void TheFailingPlaceIsFoundInBothKindsOfStack()
    {
        var server = ErrorDiagnostics.Analyze("System.Exception", "boom",
        [
            new ErrorFrame("   at CmlLib.Core.Check()\n   at Gml.Core.Helpers.Game.GameDownloader.GetProcessAsync(Options o) " +
                           "in /src/Gml.Core/Helpers/Game/GameDownloader.cs:line 635\n   at Gml.Web.Api.Handler.Run()", null, 0)
        ], true);
        var launcher = ErrorDiagnostics.Analyze("System.Exception", "boom",
        [
            new ErrorFrame("Gml.Launcher.Program.Main", "Program.cs", 20),
            new ErrorFrame("Gml.Launcher.ViewModels.OverviewPageViewModel.Play", "OverviewPageViewModel.cs", 77),
            new ErrorFrame("System.IO.File.Open", null, 0)
        ], false);

        Assert.That(server.Location, Does.EndWith("(GameDownloader.cs:635)"));
        Assert.That(server.Component, Does.StartWith("Gml.Core"));
        Assert.That(launcher.Location, Does.Contain("OverviewPageViewModel.Play (OverviewPageViewModel.cs:77)"));
        Assert.That(launcher.Component, Does.StartWith("Gml.Launcher"));
    }

    [Test]
    public void EnvelopeKeepsDeviceDetailsAndSurvivesMissingParts()
    {
        const string envelope =
            "{\"event_id\":\"1\"}\n{\"type\":\"event\",\"length\":1}\n" +
            "{\"level\":\"fatal\",\"release\":\"launcher@5.2\",\"tags\":{\"player\":\"Steve\"}," +
            "\"extra\":{\"ram.setting\":2048},\"contexts\":{\"device\":{\"timezone\":\"UTC\"},\"gpu\":{\"name\":\"RTX\"}}," +
            "\"user\":{\"ip_address\":\"{{auto}}\"},\"exception\":{\"values\":[{\"type\":\"X\",\"value\":\"y\"}]}}";

        var bug = SentryEnvelope.Parse(envelope, "10.0.0.1")!;

        Assert.That(bug.IpAddress, Is.EqualTo("10.0.0.1"));
        Assert.That(bug.Level, Is.EqualTo("fatal"));
        Assert.That(bug.Release, Is.EqualTo("launcher@5.2"));
        Assert.That(bug.Details!["player"], Is.EqualTo("Steve"));
        Assert.That(bug.Details["ram.setting"], Is.EqualTo("2048"));
        Assert.That(bug.Details["gpu.name"], Is.EqualTo("RTX"));

        Assert.That(SentryEnvelope.Parse("{\"event_id\":\"1\"}\n{\"type\":\"session\"}\n{\"status\":\"ok\"}", null),
            Is.Null);
        Assert.That(SentryEnvelope.Parse("not json at all", null), Is.Null);
        Assert.That(SentryEnvelope.Parse(string.Empty, null), Is.Null);
    }

    private (CleanupPreview Preview, List<string> Logins) Find(CleanupCriteria criteria) =>
        _cleanup.Find(criteria, ["11111111-2222-3333-4444-555555555555"], _ => false);

    private void AddPlayer(string name, string uuid, DateTime lastAuth, string? hwid, bool banned = false)
    {
        var value = JsonSerializer.Serialize(new
        {
            Name = name, Uuid = uuid, IsBanned = banned,
            AuthHistory = new[] { new { Date = lastAuth, Hwid = hwid, Device = "windows" } }
        });

        using var game = AdminPaths.Open(_paths.GameDatabasePath);
        using var command = game.CreateCommand();
        command.CommandText = "INSERT INTO UserStorageItem(Login, Uuid, TypeName, Value) VALUES(@l, @u, 't', @v)";
        command.Parameters.AddWithValue("@l", name);
        command.Parameters.AddWithValue("@u", uuid);
        command.Parameters.AddWithValue("@v", value);
        command.ExecuteNonQuery();
    }

    private string? PlayerValue(string login)
    {
        using var game = AdminPaths.Open(_paths.GameDatabasePath);
        using var command = game.CreateCommand();
        command.CommandText = "SELECT Value FROM UserStorageItem WHERE Login = @l";
        command.Parameters.AddWithValue("@l", login);

        return command.ExecuteScalar() as string;
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
