using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Giro.Application.Common.Interfaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Giro.Infrastructure.Security;

public sealed class DataProtectionSecretProtector(IDataProtectionProvider provider) : ISecretProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("Giro.EnterpriseSecrets.v1");

    public string Protect(string plaintext) => _protector.Protect(plaintext);

    public string Unprotect(string ciphertext) => _protector.Unprotect(ciphertext);
}

public sealed class PublicUrlProvider(IConfiguration configuration) : IPublicUrlProvider
{
    public string BaseUrl => configuration["PublicBaseUrl"] ?? "http://localhost:8080";
}

public sealed class WebhookNotificationDispatcher(
    HttpClient httpClient,
    ILogger<WebhookNotificationDispatcher> logger) : INotificationDispatcher
{
    public async Task DispatchAsync(
        string webhookUrl,
        string? signingSecret,
        string eventType,
        object payload,
        CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(new
        {
            eventType,
            occurredAtUtc = DateTimeOffset.UtcNow,
            data = payload
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, webhookUrl)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Giro-Event", eventType);

        if (!string.IsNullOrWhiteSpace(signingSecret))
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(signingSecret));
            var sig = Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(json)));
            request.Headers.Add("X-Giro-Signature", $"sha256={sig}");
        }

        try
        {
            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Enterprise webhook {Url} returned HTTP {StatusCode} for event {EventType}",
                    webhookUrl, (int)response.StatusCode, eventType);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed delivering webhook notification {EventType} to {Url}", eventType, webhookUrl);
            throw;
        }
    }
}
