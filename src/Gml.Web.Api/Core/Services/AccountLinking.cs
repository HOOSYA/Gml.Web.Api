using Gml.Dto.Player;
using Gml.Models.User;

namespace Gml.Web.Api.Core.Services;

/// <summary>
/// Finds accounts that belong to the same person.
/// A shared machine (HWID) links accounts transitively. A shared address is only a hint and is not transitive.
/// </summary>
public class AccountLinking
{
    public const int AccountLimit = 3;

    private static readonly string[] Placeholders =
    [
        "notfound", "defaultstring", "tobefilledbyoem", "none", "na", "unknown", "systemserialnumber",
        "baseboardserialnumber", "notapplicable", "notspecified", "serialnumber", "123456789"
    ];

    private readonly Dictionary<string, AuthUser> _users;
    private readonly Dictionary<string, string> _parent = new();
    private readonly Dictionary<string, List<AuthUser>> _clusters = new();
    private readonly Dictionary<string, HashSet<string>> _addressOwners = new();

    public AccountLinking(IEnumerable<AuthUser> users)
    {
        _users = users.Where(u => !string.IsNullOrEmpty(u.Uuid))
            .GroupBy(u => u.Uuid)
            .ToDictionary(g => g.Key, g => g.First());

        var machineOwners = new Dictionary<string, string>();

        foreach (var user in _users.Values)
        {
            _parent[user.Uuid] = user.Uuid;

            foreach (var key in user.AuthHistory.SelectMany(h => MachineKeys(h.Hwid)))
            {
                if (machineOwners.TryGetValue(key, out var owner))
                    Union(owner, user.Uuid);
                else
                    machineOwners[key] = user.Uuid;
            }

            foreach (var address in Addresses(user))
            {
                if (!_addressOwners.TryGetValue(address, out var owners))
                    _addressOwners[address] = owners = [];

                owners.Add(user.Uuid);
            }
        }

        foreach (var user in _users.Values)
        {
            var root = Find(user.Uuid);

            if (!_clusters.TryGetValue(root, out var members))
                _clusters[root] = members = [];

            members.Add(user);
        }
    }

    /// <summary>How many accounts use the same machine(s) as this one, itself included.</summary>
    public int MachineAccountsCount(string uuid)
    {
        return _users.ContainsKey(uuid) ? _clusters[Find(uuid)].Count : 1;
    }

    public List<LinkedAccountDto> LinkedAccounts(string uuid)
    {
        if (!_users.TryGetValue(uuid, out var user))
            return [];

        var byHwid = _clusters[Find(uuid)].Select(u => u.Uuid).ToHashSet();
        var byIp = Addresses(user).SelectMany(a => _addressOwners[a]).ToHashSet();

        return byHwid.Union(byIp)
            .Where(id => id != uuid)
            .Select(id => new LinkedAccountDto
            {
                Uuid = id,
                Name = _users[id].Name,
                ByHwid = byHwid.Contains(id),
                ByIp = byIp.Contains(id),
                IsBanned = _users[id].IsBanned,
                IsBannedPermanent = _users[id].IsBannedPermanent
            })
            .OrderByDescending(a => a.ByHwid)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Accounts grouped by machine, biggest groups first.</summary>
    public List<PlayerGroupDto> GroupsByHwid(int minAccounts)
    {
        return Sort(_clusters.Values
            .Where(members => members.Count >= minAccounts)
            .Select(members => ToGroup(
                members.Select(m => m.Uuid).Order(StringComparer.Ordinal).First(),
                members,
                _ => true))
            // accounts without a usable HWID are not a "machine"
            .Where(g => g.Hwids.Count > 0));
    }

    /// <summary>Accounts grouped by external address.</summary>
    public List<PlayerGroupDto> GroupsByIp(int minAccounts)
    {
        return Sort(_addressOwners
            .Where(pair => pair.Value.Count >= minAccounts)
            .Select(pair => ToGroup(pair.Key, pair.Value.Select(id => _users[id]).ToList(),
                h => h.Address == pair.Key)));
    }

    /// <summary>
    /// Accounts grouped by LAN address behind the same external address:
    /// addresses like 192.168.1.2 repeat in unrelated homes, so a LAN address alone means nothing.
    /// </summary>
    public List<PlayerGroupDto> GroupsByLocalIp(int minAccounts)
    {
        var owners = new Dictionary<(string External, string Local), Dictionary<string, AuthUser>>();

        foreach (var user in _users.Values)
        foreach (var entry in user.AuthHistory)
        {
            if (string.IsNullOrWhiteSpace(entry.Address))
                continue;

            foreach (var local in SplitLocal(entry.LocalAddress))
            {
                if (!owners.TryGetValue((entry.Address, local), out var members))
                    owners[(entry.Address, local)] = members = new Dictionary<string, AuthUser>();

                members[user.Uuid] = user;
            }
        }

        return Sort(owners
            .Where(pair => pair.Value.Count >= minAccounts)
            .Select(pair => ToGroup($"{pair.Key.External} | {pair.Key.Local}", pair.Value.Values.ToList(),
                h => h.Address == pair.Key.External && SplitLocal(h.LocalAddress).Contains(pair.Key.Local))));
    }

    public static IEnumerable<string> SplitLocal(string? localAddress)
    {
        return (localAddress ?? string.Empty).Split(',',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Keys identifying a machine. HWID is "cpu-motherboard-disk-disk...". The disk list changes when a flash
    /// drive is plugged in, so the cpu + motherboard pair is a key of its own when the board has a real serial.
    /// The cpu id alone is the same for every CPU of one model and never links anything.
    /// </summary>
    public static IEnumerable<string> MachineKeys(string? hwid)
    {
        if (string.IsNullOrWhiteSpace(hwid))
            yield break;

        var parts = hwid.Split('-', StringSplitOptions.TrimEntries);

        if (parts.Length < 3)
            yield break;

        var board = parts[1];
        var disks = parts.Skip(2).ToArray();

        if (IsMeaningful(board))
            yield return $"board:{parts[0]}|{board}".ToUpperInvariant();

        if (IsMeaningful(board) || disks.Any(IsMeaningful))
            yield return $"full:{string.Join('-', parts)}".ToUpperInvariant();
    }

    private static bool IsMeaningful(string value)
    {
        var compact = new string(value.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

        return compact.Length >= 5
               && compact.Distinct().Count() > 1
               && !Placeholders.Contains(compact);
    }

    private static IEnumerable<string> Addresses(AuthUser user)
    {
        return user.AuthHistory
            .Select(h => h.Address)
            .Where(a => !string.IsNullOrWhiteSpace(a) && a != "::1" && !a.StartsWith("127."))
            .Select(a => a!)
            .Distinct();
    }

    private PlayerGroupDto ToGroup(string key, List<AuthUser> members, Func<AuthUserHistory, bool> entryFilter)
    {
        var entries = members.SelectMany(m => m.AuthHistory).Where(entryFilter).ToList();

        return new PlayerGroupDto
        {
            Key = key,
            Hwids = entries.Select(e => e.Hwid)
                .Where(h => MachineKeys(h).Any())
                .Select(h => h!)
                .Distinct()
                .ToList(),
            Addresses = entries.Select(e => e.Address)
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Select(a => a!)
                .Distinct()
                .ToList(),
            AccountsCount = members.Count,
            ExceedsLimit = members.Count > AccountLimit,
            LastAuth = entries.Count > 0 ? entries.Max(e => e.Date) : null,
            Accounts = members
                .Select(m => new PlayerGroupMemberDto
                {
                    Uuid = m.Uuid,
                    Name = m.Name,
                    IsBanned = m.IsBanned,
                    IsBannedPermanent = m.IsBannedPermanent,
                    LastAuth = LastAuth(m)
                })
                .OrderByDescending(m => m.LastAuth)
                .ToList()
        };
    }

    public static DateTime? FirstAuth(AuthUser user)
    {
        return user.AuthHistory.Count > 0 ? user.AuthHistory.Min(h => h.Date) : null;
    }

    public static DateTime? LastAuth(AuthUser user)
    {
        return user.AuthHistory.Count > 0 ? user.AuthHistory.Max(h => h.Date) : null;
    }

    private static List<PlayerGroupDto> Sort(IEnumerable<PlayerGroupDto> groups)
    {
        return groups.OrderByDescending(g => g.AccountsCount).ThenByDescending(g => g.LastAuth).ToList();
    }

    private string Find(string uuid)
    {
        while (_parent[uuid] != uuid)
            uuid = _parent[uuid] = _parent[_parent[uuid]];

        return uuid;
    }

    private void Union(string first, string second)
    {
        _parent[Find(second)] = Find(first);
    }
}
