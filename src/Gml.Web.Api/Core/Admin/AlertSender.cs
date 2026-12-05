using System.Net.Http.Json;
using System.Text.RegularExpressions;

namespace Gml.Web.Api.Core.Admin;

/// <summary>
///     Sends a message to Discord or Telegram. Only these two services can be addressed, so the setting cannot be
///     used to make the server call an arbitrary address. Messages carry counters, never player data.
/// </summary>
public partial class AlertSender(IHttpClientFactory clients)
{
    [GeneratedRegex(@"^https://(discord\.com|discordapp\.com)/api/webhooks/\d+/[\w-]+$")]
    private static partial Regex DiscordWebhook();

    [GeneratedRegex(@"^\d+:[\w-]+$")]
    private static partial Regex TelegramToken();

    [GeneratedRegex(@"^(-?\d+|@\w+)$")]
    private static partial Regex TelegramChat();

    public static string? Validate(AlertSettings settings)
    {
        return settings.Kind switch
        {
            "discord" when DiscordWebhook().IsMatch(settings.DiscordWebhook ?? string.Empty) => null,
            "discord" => "Нужна ссылка вебхука вида https://discord.com/api/webhooks/…",
            "telegram" when TelegramToken().IsMatch(settings.TelegramToken ?? string.Empty) &&
                            TelegramChat().IsMatch(settings.TelegramChat ?? string.Empty) => null,
            "telegram" => "Нужны токен бота (123:abc) и номер чата или @канал",
            _ => "Неизвестный способ оповещения"
        };
    }

    public async Task<bool> Send(AlertSettings settings, string text)
    {
        if (Validate(settings) is not null) return false;

        using var client = clients.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);

        try
        {
            using var response = settings.Kind == "discord"
                ? await client.PostAsJsonAsync(settings.DiscordWebhook, new { content = text })
                : await client.PostAsJsonAsync($"https://api.telegram.org/bot{settings.TelegramToken}/sendMessage",
                    new { chat_id = settings.TelegramChat, text });

            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}
