using Gml.Models.User;
using Gml.Web.Api.Core.Services;

namespace Gml.WebApi.Tests;

public class AccountLinkingTests
{
    private static AuthUser User(string name, params (string? Hwid, string? Ip, string? Local)[] history)
    {
        return new AuthUser
        {
            Uuid = name,
            Name = name,
            AuthHistory = history.Select(h => new AuthUserHistory
            {
                Date = DateTime.UtcNow, Hwid = h.Hwid, Address = h.Ip, LocalAddress = h.Local,
                Device = "test", Protocol = "HTTP/1.1"
            }).ToList()
        };
    }

    [Test]
    public void SharedMachineLinksAccountsTransitively()
    {
        var linking = new AccountLinking([
            User("a", ("CPU1-BOARD11111-DISK11111", "1.1.1.1", null)),
            User("b", ("CPU1-BOARD11111-DISK11111-FLASH999", "2.2.2.2", null),
                ("CPU2-BOARD22222-DISK22222", "2.2.2.2", null)),
            User("c", ("CPU2-BOARD22222-DISK22222", "3.3.3.3", null)),
            User("d", ("CPU3-BOARD33333-DISK33333", "4.4.4.4", null))
        ]);

        Assert.Multiple(() =>
        {
            Assert.That(linking.MachineAccountsCount("a"), Is.EqualTo(3));
            Assert.That(linking.MachineAccountsCount("d"), Is.EqualTo(1));
            Assert.That(linking.LinkedAccounts("a").Select(x => x.Name), Is.EquivalentTo(new[] { "b", "c" }));
            Assert.That(linking.GroupsByHwid(2), Has.Count.EqualTo(1));
            Assert.That(linking.GroupsByHwid(2)[0].ExceedsLimit, Is.False);
        });
    }

    [Test]
    public void FourAccountsOnOneMachineExceedTheLimit()
    {
        var linking = new AccountLinking(Enumerable.Range(1, 4)
            .Select(i => User($"p{i}", ("CPU1-BOARD11111-DISK11111", "1.1.1.1", null))));

        Assert.That(linking.GroupsByHwid(2)[0].ExceedsLimit, Is.True);
    }

    [TestCase("CPU1-Default string-")]
    [TestCase("CPU1-To be filled by O.E.M.-0000000000")]
    [TestCase("NOT_FOUND-NOT_FOUND-")]
    [TestCase("")]
    public void PlaceholderHardwareLinksNobody(string hwid)
    {
        var linking = new AccountLinking([User("a", (hwid, null, null)), User("b", (hwid, null, null))]);

        Assert.That(linking.MachineAccountsCount("a"), Is.EqualTo(1));
    }

    [Test]
    public void SameCpuModelWithDifferentDisksIsNotTheSameMachine()
    {
        var linking = new AccountLinking([
            User("a", ("CPU1-Default string-DISK11111", null, null)),
            User("b", ("CPU1-Default string-DISK22222", null, null))
        ]);

        Assert.That(linking.MachineAccountsCount("a"), Is.EqualTo(1));
    }

    [Test]
    public void SharedAddressIsOnlyAHint()
    {
        var linking = new AccountLinking([
            User("a", ("CPU1-BOARD11111-DISK11111", "5.5.5.5", "192.168.1.2")),
            User("b", ("CPU2-BOARD22222-DISK22222", "5.5.5.5", "192.168.1.2")),
            User("c", ("CPU3-BOARD33333-DISK33333", "6.6.6.6", "192.168.1.2"))
        ]);

        var linked = linking.LinkedAccounts("a");

        Assert.Multiple(() =>
        {
            Assert.That(linking.MachineAccountsCount("a"), Is.EqualTo(1));
            Assert.That(linked, Has.Count.EqualTo(1));
            Assert.That(linked[0].ByIp, Is.True);
            Assert.That(linked[0].ByHwid, Is.False);
            Assert.That(linking.GroupsByIp(2).Single().AccountsCount, Is.EqualTo(2));
            // the same LAN address behind another external address is a different home
            Assert.That(linking.GroupsByLocalIp(2).Single().AccountsCount, Is.EqualTo(2));
        });
    }
}
