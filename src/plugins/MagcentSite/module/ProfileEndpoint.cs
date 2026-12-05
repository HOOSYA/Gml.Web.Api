using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using Gml.Web.Api.EndpointSDK;
using GmlCore.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Gml.Plugin.MagcentSite;

/// <summary>
/// Balance and site avatar of the signed in player. The name comes only from the player's token,
/// so nobody can ask about somebody else.
/// </summary>
[Path("GET", "/api/v1/magcent/profile", true)]
public class ProfileEndpoint : IPluginEndpoint
{
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(30);
    private static readonly ConcurrentDictionary<string, (DateTime Until, string Profile)> Cache = new();

    public async Task Execute(HttpContext context, IGmlManager gmlManager, IServiceProvider serviceProvider)
    {
        var name = context.User.FindFirstValue(ClaimTypes.Name);

        if (context.User.Identity?.IsAuthenticated != true || !context.User.IsInRole("Player") ||
            string.IsNullOrWhiteSpace(name))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (Cache.TryGetValue(name, out var cached) && cached.Until > DateTime.UtcNow)
        {
            await Write(context, cached.Profile);
            return;
        }

        var site = (await gmlManager.Integrations.GetActiveAuthService())?.Endpoint;
        var key = ReadKey();

        if (key is null || !Uri.TryCreate(site, UriKind.Absolute, out var siteUri))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        try
        {
            using var client = serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient();
            client.Timeout = TimeSpan.FromSeconds(10);

            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{siteUri.GetLeftPart(UriPartial.Authority)}/api/magcentlauncher/profile/{Uri.EscapeDataString(name)}");
            request.Headers.Add("X-Launcher-Key", key);
            request.Headers.Add("Accept", "application/json");

            using var response = await client.SendAsync(request, context.RequestAborted);

            var profile = response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync() : null;

            if (profile is null || !IsProfile(profile))
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            Cache[name] = (DateTime.UtcNow + CacheTime, profile);
            await Write(context, profile);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
        }
    }

    private static bool IsProfile(string text)
    {
        using var json = JsonDocument.Parse(text);
        return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("money", out _);
    }

    private static Task Write(HttpContext context, string profile)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsync(profile);
    }

    // the same key as in plugins/magcentlauncher/key.txt on the site
    private static string? ReadKey()
    {
        var file = Path.Combine(Path.GetDirectoryName(typeof(ProfileEndpoint).Assembly.Location)!, "key.txt");
        var key = File.Exists(file) ? File.ReadAllText(file).Trim() : null;

        return string.IsNullOrEmpty(key) ? null : key;
    }
}
