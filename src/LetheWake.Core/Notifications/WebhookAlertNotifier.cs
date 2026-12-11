using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Security;

namespace LetheWake.Core.Notifications;

/// <summary>
/// Zero-dependency webhook alert notifier supporting WeCom, DingTalk, Feishu, and generic JSON payloads.
/// </summary>
public sealed class WebhookAlertNotifier : IAlertNotifier, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;

    public WebhookAlertNotifier(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsClient = false;
        }
        else
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            _ownsClient = true;
        }
    }

    public async Task SendAsync(AlertConfig config, AlertNotification notification, CancellationToken ct)
    {
        if (config.Channel == AlertChannelKind.None)
        {
            return;
        }

        var url = CredentialResolver.ResolveWebhookUrl(config);
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var payloadJson = BuildPayload(config.Channel, notification);
        using var content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
        using var response = await _httpClient.PostAsync(url, content, ct);
        response.EnsureSuccessStatusCode();
    }

    public static string BuildPayload(AlertChannelKind channel, AlertNotification notification)
    {
        var fullText = $"[{notification.Severity}] {notification.Title}\n{notification.Body}\nCode: {notification.Code} | Time(UTC): {notification.OccurredAtUtc:O}";

        return channel switch
        {
            AlertChannelKind.WeCom => JsonSerializer.Serialize(new
            {
                msgtype = "markdown",
                markdown = new { content = $"**{notification.Title}**\n> {notification.Body}\n> Code: `{notification.Code}`" }
            }),

            AlertChannelKind.DingTalk => JsonSerializer.Serialize(new
            {
                msgtype = "text",
                text = new { content = fullText }
            }),

            AlertChannelKind.Feishu => JsonSerializer.Serialize(new
            {
                msg_type = "text",
                content = new { text = fullText }
            }),

            _ => JsonSerializer.Serialize(new
            {
                notification.Severity,
                notification.Code,
                notification.Title,
                notification.Body,
                notification.OccurredAtUtc
            })
        };
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}
