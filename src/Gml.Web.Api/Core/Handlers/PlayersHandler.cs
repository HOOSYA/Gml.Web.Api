using System.Collections.Frozen;
using System.Net;
using AutoMapper;
using Gml.Dto.Messages;
using Gml.Dto.Player;
using Gml.Models.User;
using Gml.Web.Api.Core.Admin;
using Gml.Web.Api.Data;
using Gml.Web.Api.Core.Hubs.Controllers;
using Gml.Web.Api.Core.Services;
using GmlCore.Interfaces;
using GmlCore.Interfaces.User;

namespace Gml.Web.Api.Core.Handlers;

public class PlayersHandler : IPlayersHandler
{
    public static async Task<IResult> GetPlayers(
        IGmlManager gmlManager,
        IMapper mapper,
        PlayersController playersController,
        int? take,
        int? offset,
        string? findName,
        string? findUuid,
        string? findIp,
        string? findHwid,
        bool? onlyBlocked,
        bool? onlyDeviceBlocked,
        PlayersSortBy? sortBy,
        bool? sortDesc,
        string? findLocalIp,
        DateTime? authFrom,
        DateTime? authTo,
        bool? onlyMultiAccounts,
        bool? onlyLauncherStarted,
        bool? withoutHwid)
    {
        var hasAdvancedFilters =
            !string.IsNullOrWhiteSpace(findUuid) ||
            !string.IsNullOrWhiteSpace(findIp) ||
            !string.IsNullOrWhiteSpace(findHwid) ||
            (onlyBlocked.HasValue && onlyBlocked.Value) ||
            (onlyDeviceBlocked.HasValue && onlyDeviceBlocked.Value) ||
            sortBy.HasValue ||
            !string.IsNullOrWhiteSpace(findLocalIp) ||
            authFrom.HasValue ||
            authTo.HasValue ||
            onlyMultiAccounts == true ||
            onlyLauncherStarted == true ||
            withoutHwid == true;

        IEnumerable<IUser> players;

        // Linking needs every account, not only the requested page.
        var allUsers = (await gmlManager.Users.GetUsers()).ToList();
        var linking = new AccountLinking(allUsers.OfType<AuthUser>());

        if (hasAdvancedFilters)
        {
            players = allUsers;

            if (!string.IsNullOrWhiteSpace(findName))
            {
                var namePart = findName.Trim();
                players = players.Where(u =>
                    (!string.IsNullOrEmpty(u.Name) && u.Name.Contains(namePart, StringComparison.OrdinalIgnoreCase)));
            }

            if (!string.IsNullOrWhiteSpace(findUuid))
            {
                var uuidPart = findUuid.Trim();
                players = players.Where(u =>
                    !string.IsNullOrEmpty(u.Uuid) && u.Uuid!.Contains(uuidPart, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(findIp))
            {
                var ipPart = findIp.Trim();
                players = players.Where(u => (u is AuthUser au) && au.AuthHistory.Any(h =>
                    !string.IsNullOrEmpty(h.Address) &&
                    h.Address!.Contains(ipPart, StringComparison.OrdinalIgnoreCase)));
            }

            if (!string.IsNullOrWhiteSpace(findHwid))
            {
                var hwidPart = findHwid.Trim();
                players = players.Where(u => (u is AuthUser au) && au.AuthHistory.Any(h =>
                    !string.IsNullOrEmpty(h.Hwid) && h.Hwid!.Contains(hwidPart, StringComparison.OrdinalIgnoreCase)));
            }

            if (!string.IsNullOrWhiteSpace(findLocalIp))
            {
                var ipPart = findLocalIp.Trim();
                players = players.Where(u => (u is AuthUser au) && au.AuthHistory.Any(h =>
                    !string.IsNullOrEmpty(h.LocalAddress) &&
                    h.LocalAddress!.Contains(ipPart, StringComparison.OrdinalIgnoreCase)));
            }

            if (authFrom.HasValue || authTo.HasValue)
            {
                var from = authFrom?.ToUniversalTime() ?? DateTime.MinValue;
                var to = authTo?.ToUniversalTime() ?? DateTime.MaxValue;
                players = players.Where(u => (u is AuthUser au) && au.AuthHistory.Any(h =>
                    h.Date.ToUniversalTime() >= from && h.Date.ToUniversalTime() <= to));
            }

            if (onlyMultiAccounts == true)
            {
                players = players.Where(u => linking.MachineAccountsCount(u.Uuid) > AccountLinking.AccountLimit);
            }

            if (onlyLauncherStarted == true)
            {
                players = players.Where(u => playersController.GetLauncherConnection(u.Name, out _));
            }

            if (withoutHwid == true)
            {
                players = players.Where(u => u is not AuthUser au ||
                                             au.AuthHistory.All(h => string.IsNullOrWhiteSpace(h.Hwid)));
            }

            if (onlyDeviceBlocked == true)
            {
                players = players.Where(u => u.IsBannedPermanent);
            }
            else if (onlyBlocked == true)
            {
                players = players.Where(u => u.IsBanned);
            }

            var desc = sortDesc ?? true;
            if (sortBy.HasValue)
            {
                switch (sortBy.Value)
                {
                    case PlayersSortBy.AuthCount:
                        players = desc
                            ? players.OrderByDescending(u => (u is AuthUser au) ? au.AuthHistory.Count : 0)
                            : players.OrderBy(u => (u is AuthUser au) ? au.AuthHistory.Count : 0);
                        break;
                    case PlayersSortBy.SessionExpiry:
                        players = desc
                            ? players.OrderByDescending(u => u.ServerExpiredDate)
                            : players.OrderBy(u => u.ServerExpiredDate);
                        break;
                    case PlayersSortBy.LastAuth:
                        players = desc
                            ? players.OrderByDescending(u => u is AuthUser au ? AccountLinking.LastAuth(au) : null)
                            : players.OrderBy(u => u is AuthUser au ? AccountLinking.LastAuth(au) : null);
                        break;
                    case PlayersSortBy.LinkedAccounts:
                        players = desc
                            ? players.OrderByDescending(u => linking.MachineAccountsCount(u.Uuid))
                            : players.OrderBy(u => linking.MachineAccountsCount(u.Uuid));
                        break;
                    case PlayersSortBy.Name:
                    default:
                        players = desc
                            ? players.OrderByDescending(u => u.Name)
                            : players.OrderBy(u => u.Name);
                        break;
                }
            }

            var skip = Math.Max(0, offset ?? 0);
            var takeCount = Math.Max(1, take ?? 20);
            players = players.Skip(skip).Take(takeCount);
        }
        else
        {
            players = await gmlManager.Users.GetUsers(take ?? 20, offset ?? 0, findName ?? string.Empty);
        }

        var result = mapper.Map<List<ExtendedPlayerReadDto>>(players);
        foreach (var dto in result)
        {
            dto.IsLauncherStarted = playersController.GetLauncherConnection(dto.Name, out _);
            dto.LinkedAccounts = linking.LinkedAccounts(dto.Uuid);
            dto.HwidAccountsCount = linking.MachineAccountsCount(dto.Uuid);
            dto.ExceedsAccountLimit = dto.HwidAccountsCount > AccountLinking.AccountLimit;
        }

        return Results.Ok(ResponseMessage.Create(result, "Список пользователей успешно получен", HttpStatusCode.OK));
    }

    public static async Task<IResult> GetPlayerGroups(
        IGmlManager gmlManager,
        string? by,
        int? minAccounts,
        string? find,
        int? take,
        int? offset)
    {
        var linking = new AccountLinking((await gmlManager.Users.GetUsers()).OfType<AuthUser>());
        var minimum = Math.Max(2, minAccounts ?? 2);

        List<PlayerGroupDto>? groups = (by ?? "hwid").ToLowerInvariant() switch
        {
            "hwid" => linking.GroupsByHwid(minimum),
            "ip" => linking.GroupsByIp(minimum),
            "localip" => linking.GroupsByLocalIp(minimum),
            _ => null
        };

        if (groups is null)
        {
            return Results.BadRequest(ResponseMessage.Create("Неизвестный тип группировки",
                HttpStatusCode.BadRequest));
        }

        if (!string.IsNullOrWhiteSpace(find))
        {
            var part = find.Trim();
            bool Matches(string value) => value.Contains(part, StringComparison.OrdinalIgnoreCase);

            groups = groups.Where(g =>
                    Matches(g.Key) || g.Hwids.Any(Matches) || g.Addresses.Any(Matches) ||
                    g.Accounts.Any(a => Matches(a.Name)))
                .ToList();
        }

        var page = groups
            .Skip(Math.Max(0, offset ?? 0))
            .Take(Math.Clamp(take ?? 20, 1, 100))
            .ToList();

        return Results.Ok(ResponseMessage.Create(page, "Группы аккаунтов получены", HttpStatusCode.OK));
    }

    public static async Task<IResult> BanPlayer(
        IGmlManager gmlManager,
        IMapper mapper,
        IList<string> playerUuids,
        bool deviceBlock = false)
    {
        if (!playerUuids.Any())
        {
            return Results.BadRequest(ResponseMessage.Create("Не передан ни один пользователь для блокировки",
                HttpStatusCode.BadRequest));
        }

        foreach (var playerUuid in playerUuids)
        {
            var player = await gmlManager.Users.GetUserByUuid(playerUuid);

            if (player is null)
                continue;

            await player.Block(deviceBlock);
        }

        return Results.Ok(ResponseMessage.Create("Пользователь(и) успешно заблокированы", HttpStatusCode.OK));
    }

    public static async Task<IResult> RemovePlayer(
        IGmlManager gmlManager,
        IMapper mapper,
        PlayerCleanup cleanup,
        HttpContext context,
        DatabaseContext database,
        IList<string> playerUuids)
    {
        if (!playerUuids.Any())
        {
            return Results.BadRequest(ResponseMessage.Create("Не передан ни один пользователь для блокировки",
                HttpStatusCode.BadRequest));
        }

        var profiles = (await gmlManager.Profiles.GetProfiles()).ToFrozenSet();
        var actor = await AuditMiddleware.Actor(context.User, database);

        foreach (var playerUuid in playerUuids)
        {
            var player = await gmlManager.Users.GetUserByUuid(playerUuid);

            if (player is null) continue;

            if (profiles.Any(c => c.UserWhiteListGuid.Contains(playerUuid)))
            {
                return Results.BadRequest(ResponseMessage.Create(
                    $"Пользователь \"{player.Name}\" находится в белом списке, удалите его из всех профилей перед удалением!",
                    HttpStatusCode.BadRequest));
            }

            // Removed players can be brought back from the trash.
            cleanup.MoveToTrash(cleanup.LoginsByUuid([playerUuid]), actor, "удаление из списка игроков");
        }

        return Results.Ok(ResponseMessage.Create("Пользователь(и) успешно заблокированы", HttpStatusCode.OK));
    }

    public static async Task<IResult> PardonPlayer(
        IGmlManager gmlManager,
        IMapper mapper,
        IList<string> playerUuids,
        bool deviceUnblock = false)
    {
        if (!playerUuids.Any())
        {
            return Results.BadRequest(ResponseMessage.Create("Не передан ни один пользователь для блокировки",
                HttpStatusCode.BadRequest));
        }

        foreach (var playerUuid in playerUuids)
        {
            var player = await gmlManager.Users.GetUserByUuid(playerUuid);

            if (player is null) continue;

            await player.Unblock(deviceUnblock);
        }

        return Results.Ok(ResponseMessage.Create("Пользователь(и) успешно разблокированы", HttpStatusCode.OK));
    }
}

public enum PlayersSortBy
{
    Name = 0,
    AuthCount = 1,
    SessionExpiry = 2,
    LastAuth = 3,
    LinkedAccounts = 4
}