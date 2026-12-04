using System.Collections.Frozen;
using System.Diagnostics.Tracing;
using System.Net;
using System.Text;
using Gml.Dto.Messages;
using Gml.Web.Api.Core.Options;
using Gml.Web.Api.Core.Services;
using GmlCore.Interfaces;
using GmlCore.Interfaces.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Gml.Web.Api.Core.Handlers;

public abstract class PluginHandler : IPluginHandler
{
    public static async Task<IResult> RemovePlugin(Guid id, PluginsService pluginsService, IGmlManager manager)
    {
        try
        {
            if (await pluginsService.RemovePlugin(id))
            {
                return Results.Ok(ResponseMessage.Create("Плагин успешно удален", HttpStatusCode.OK));

            }

            var message = "Не удалось удалить расширение, необходимо выполнить принудительный перезапуск Gml.";
            await manager.Notifications.SendMessage(message, NotificationType.Fatal);
            return Results.BadRequest(ResponseMessage.Create(message, HttpStatusCode.OK));

        }
        catch (Exception exception)
        {
            return Results.BadRequest(ResponseMessage.Create(exception.Message, HttpStatusCode.OK));
        }
    }

    public static Task<IResult> GetInstalledPlugins(PluginsService pluginsService)
    {
        var plugins = pluginsService.Products;

        return Task.FromResult(Results.Ok(ResponseMessage.Create(plugins.Values, string.Empty, HttpStatusCode.OK)));
    }

    public static Task<IResult> GetPluginScript(PluginsService pluginsService, IGmlManager manager, Guid id)
    {
        try
        {
            var plugin = pluginsService.Products.Values.FirstOrDefault(c => c.Id == id);

            if (plugin == null)
            {
                return Task.FromResult(Results.NotFound());
            }

            var stream = pluginsService.GetFrontendPluginContent(plugin);

            if (stream is null)
            {
                return Task.FromResult(Results.NotFound());
            }

            var result = Results.File(stream, "text/javascript", "main.js");

            return Task.FromResult(result);
        }
        catch (Exception exception)
        {
            manager.BugTracker.CaptureException(exception );
            return Task.FromResult(Results.BadRequest(ResponseMessage.Create(exception.Message, HttpStatusCode.OK)));
        }
    }
    public static async Task<IResult> GetPluginByPlaceScript(PluginsService pluginsService, IGmlManager manager, PluginsService.PluginPlace place)
    {
        try
        {
            var plugins = (await pluginsService.GetPlugins(place)).ToFrozenSet();

            if (plugins.Count == 0)
            {
                return Results.NotFound();
            }

            var content = string.Join("\n", plugins);
            var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));

            var result = Results.File(stream, "text/javascript", "main.js");

            return result;
        }
        catch (Exception exception)
        {
            manager.BugTracker.CaptureException(exception );
            return Results.BadRequest(ResponseMessage.Create(exception.Message, HttpStatusCode.OK));
        }
    }

    public static async Task<IResult> UploadPlugin(HttpContext context, PluginsService pluginsService)
    {
        if (!context.Request.HasFormContentType ||
            (await context.Request.ReadFormAsync()).Files.FirstOrDefault() is not { Length: > 0 } file)
        {
            return Results.BadRequest(ResponseMessage.Create("Не передан архив модуля", HttpStatusCode.BadRequest));
        }

        await using var stream = file.OpenReadStream();
        var error = await pluginsService.AddToCatalog(stream);

        return error is null
            ? Results.Ok(ResponseMessage.Create("Модуль добавлен в каталог", HttpStatusCode.OK))
            : Results.BadRequest(ResponseMessage.Create(error, HttpStatusCode.BadRequest));
    }

    public static Task<IResult> GetCatalog(PluginsService pluginsService)
    {
        return Task.FromResult(Results.Ok(ResponseMessage.Create(pluginsService.GetCatalog(), string.Empty,
            HttpStatusCode.OK)));
    }

    public static Task<IResult> RemoveFromCatalog(Guid id, PluginsService pluginsService)
    {
        return Task.FromResult(pluginsService.RemoveFromCatalog(id)
            ? Results.Ok(ResponseMessage.Create("Модуль убран из каталога", HttpStatusCode.OK))
            : Results.NotFound(ResponseMessage.Create("Модуля нет в каталоге", HttpStatusCode.NotFound)));
    }

    public static async Task<IResult> InstallPlugin(PluginInstallDto plugin, PluginsService pluginsService)
    {
        var error = await pluginsService.Install(plugin.Id);

        return error is null
            ? Results.Ok(ResponseMessage.Create("Модуль установлен", HttpStatusCode.OK))
            : Results.BadRequest(ResponseMessage.Create(error, HttpStatusCode.BadRequest));
    }
}

public record PluginInstallDto(Guid Id);
