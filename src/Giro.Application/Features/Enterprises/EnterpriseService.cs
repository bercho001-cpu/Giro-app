using System.Text.Json;
using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Giro.Domain.Entities;
using Giro.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Giro.Application.Features.Enterprises;

public sealed record CreateEnterpriseRequest(
    string Name,
    string Slug,
    string DefaultCurrency = "USD",
    string Timezone = "UTC",
    PaymentProviderType DefaultPaymentProvider = PaymentProviderType.Stripe,
    string? NotificationWebhookUrl = null,
    string? WebhookSigningSecret = null);

public sealed record ConfigureAgentRequest(
    string AgentName,
    string Persona,
    string SystemInstructions,
    string ModelName = "gemini-2.5-flash",
    double Temperature = 0.4,
    string Language = "en",
    string? GreetingMessage = null,
    string? BookingPolicy = null,
    string? SuccessRedirectUrl = null,
    string? CancelRedirectUrl = null);

public sealed record ConfigurePaymentProviderRequest(
    PaymentProviderType Provider,
    bool IsEnabled,
    bool UseSandbox,
    JsonElement Credentials,
    string? WebhookSecret = null,
    string? ExternalWebhookId = null);

public sealed record EnterpriseSummaryDto(
    Guid Id,
    string Name,
    string Slug,
    string DefaultCurrency,
    string Timezone,
    PaymentProviderType DefaultPaymentProvider,
    string? NotificationWebhookUrl,
    bool IsActive,
    AgentConfigDto? Agent,
    IReadOnlyList<PaymentConfigDto> PaymentProviders);

public sealed record AgentConfigDto(
    string AgentName,
    string Persona,
    string SystemInstructions,
    string ModelName,
    double Temperature,
    string Language,
    string? GreetingMessage,
    string? BookingPolicy,
    string? SuccessRedirectUrl,
    string? CancelRedirectUrl);

public sealed record PaymentConfigDto(
    PaymentProviderType Provider,
    bool IsEnabled,
    bool UseSandbox,
    bool HasCredentials,
    bool HasWebhookSecret,
    string? ExternalWebhookId);

public sealed class EnterpriseService(IGiroDbContext db, ISecretProtector secretProtector)
{
    public async Task<Result<EnterpriseSummaryDto>> CreateAsync(CreateEnterpriseRequest request, CancellationToken ct)
    {
        var normalizedSlug = request.Slug.Trim().ToLowerInvariant();
        if (await db.Enterprises.AnyAsync(e => e.Slug == normalizedSlug, ct))
            return Result<EnterpriseSummaryDto>.Failure($"Enterprise slug '{normalizedSlug}' is already taken.");

        var enterprise = new Enterprise(
            request.Name,
            normalizedSlug,
            request.DefaultCurrency,
            request.Timezone,
            request.DefaultPaymentProvider,
            request.NotificationWebhookUrl);

        if (!string.IsNullOrWhiteSpace(request.WebhookSigningSecret))
        {
            enterprise.UpdateProfile(
                enterprise.Name,
                enterprise.DefaultCurrency,
                enterprise.Timezone,
                enterprise.DefaultPaymentProvider,
                enterprise.NotificationWebhookUrl,
                secretProtector.Protect(request.WebhookSigningSecret.Trim()));
        }

        // Default AI sales agent ready to customize immediately on Gemini AI Studio free tier.
        var defaultAgent = new AgentConfiguration(
            enterprise.Id,
            agentName: $"{enterprise.Name} Assistant",
            persona: "Helpful, concise, trustworthy sales and booking representative.",
            systemInstructions: $"You represent {enterprise.Name}. Help customers discover products/trips/hotels/services, check availability, confirm details (name, email, date/slot, quantity), create orders, and share the checkout payment link so the enterprise only needs to receive the payment.",
            modelName: "gemini-2.5-flash",
            temperature: 0.4,
            language: "en");

        enterprise.SetAgentConfiguration(defaultAgent);

        db.Enterprises.Add(enterprise);
        await db.SaveChangesAsync(ct);

        return Result<EnterpriseSummaryDto>.Success(Map(enterprise));
    }

    public async Task<Result<EnterpriseSummaryDto>> GetBySlugAsync(string slug, CancellationToken ct)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        var enterprise = await db.Enterprises
            .Include(e => e.AgentConfiguration)
            .Include(e => e.PaymentConfigs)
            .FirstOrDefaultAsync(e => e.Slug == normalized, ct);

        return enterprise is null
            ? Result<EnterpriseSummaryDto>.Failure($"Enterprise '{slug}' not found.")
            : Result<EnterpriseSummaryDto>.Success(Map(enterprise));
    }

    public async Task<Result<IReadOnlyList<EnterpriseSummaryDto>>> ListAsync(CancellationToken ct)
    {
        var enterprises = await db.Enterprises
            .Include(e => e.AgentConfiguration)
            .Include(e => e.PaymentConfigs)
            .OrderBy(e => e.Name)
            .ToListAsync(ct);

        return Result<IReadOnlyList<EnterpriseSummaryDto>>.Success(enterprises.Select(Map).ToList());
    }

    public async Task<Result<AgentConfigDto>> ConfigureAgentAsync(string slug, ConfigureAgentRequest request, CancellationToken ct)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        var enterprise = await db.Enterprises
            .Include(e => e.AgentConfiguration)
            .FirstOrDefaultAsync(e => e.Slug == normalized, ct);

        if (enterprise is null)
            return Result<AgentConfigDto>.Failure($"Enterprise '{slug}' not found.");

        if (enterprise.AgentConfiguration is null)
        {
            var agent = new AgentConfiguration(
                enterprise.Id,
                request.AgentName,
                request.Persona,
                request.SystemInstructions,
                request.ModelName,
                request.Temperature,
                request.Language,
                request.GreetingMessage,
                request.BookingPolicy,
                request.SuccessRedirectUrl,
                request.CancelRedirectUrl);
            enterprise.SetAgentConfiguration(agent);
            db.AgentConfigurations.Add(agent);
        }
        else
        {
            enterprise.AgentConfiguration.Update(
                request.AgentName,
                request.Persona,
                request.SystemInstructions,
                request.ModelName,
                request.Temperature,
                request.Language,
                request.GreetingMessage,
                request.BookingPolicy,
                request.SuccessRedirectUrl,
                request.CancelRedirectUrl);
            enterprise.SetAgentConfiguration(enterprise.AgentConfiguration);
        }

        await db.SaveChangesAsync(ct);

        var cfg = enterprise.AgentConfiguration!;
        return Result<AgentConfigDto>.Success(new AgentConfigDto(
            cfg.AgentName, cfg.Persona, cfg.SystemInstructions, cfg.ModelName,
            cfg.Temperature, cfg.Language, cfg.GreetingMessage, cfg.BookingPolicy,
            cfg.SuccessRedirectUrl, cfg.CancelRedirectUrl));
    }

    public async Task<Result<PaymentConfigDto>> ConfigurePaymentProviderAsync(
        string slug,
        ConfigurePaymentProviderRequest request,
        CancellationToken ct)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        var enterprise = await db.Enterprises
            .Include(e => e.PaymentConfigs)
            .FirstOrDefaultAsync(e => e.Slug == normalized, ct);

        if (enterprise is null)
            return Result<PaymentConfigDto>.Failure($"Enterprise '{slug}' not found.");

        var validationError = ValidateProviderCredentials(request.Provider, request.Credentials);
        if (validationError is not null)
            return Result<PaymentConfigDto>.Failure(validationError);

        var protectedCreds = secretProtector.Protect(request.Credentials.GetRawText());
        var protectedWebhookSecret = string.IsNullOrWhiteSpace(request.WebhookSecret)
            ? null
            : secretProtector.Protect(request.WebhookSecret.Trim());

        var existing = enterprise.PaymentConfigs.FirstOrDefault(p => p.Provider == request.Provider);
        if (existing is null)
        {
            existing = new EnterprisePaymentConfig(
                enterprise.Id,
                request.Provider,
                request.IsEnabled,
                request.UseSandbox,
                protectedCreds,
                protectedWebhookSecret,
                request.ExternalWebhookId);
            db.EnterprisePaymentConfigs.Add(existing);
        }
        else
        {
            existing.Update(
                request.IsEnabled,
                request.UseSandbox,
                protectedCreds,
                protectedWebhookSecret ?? existing.ProtectedWebhookSecret,
                request.ExternalWebhookId ?? existing.ExternalWebhookId);
        }

        await db.SaveChangesAsync(ct);

        return Result<PaymentConfigDto>.Success(new PaymentConfigDto(
            existing.Provider,
            existing.IsEnabled,
            existing.UseSandbox,
            !string.IsNullOrWhiteSpace(existing.ProtectedCredentialsJson),
            !string.IsNullOrWhiteSpace(existing.ProtectedWebhookSecret),
            existing.ExternalWebhookId));
    }

    private static string? ValidateProviderCredentials(PaymentProviderType provider, JsonElement creds)
    {
        if (creds.ValueKind != JsonValueKind.Object)
            return "Credentials must be a JSON object.";

        return provider switch
        {
            PaymentProviderType.Stripe when !HasNonEmptyString(creds, "secretKey")
                => "Stripe requires credentials.secretKey.",
            PaymentProviderType.MercadoPago when !HasNonEmptyString(creds, "accessToken")
                => "MercadoPago requires credentials.accessToken.",
            PaymentProviderType.PayPal when !HasNonEmptyString(creds, "clientId") || !HasNonEmptyString(creds, "clientSecret")
                => "PayPal requires credentials.clientId and credentials.clientSecret.",
            _ => null
        };
    }

    private static bool HasNonEmptyString(JsonElement obj, string propertyName)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(prop.Value.GetString()))
                return true;
        }
        return false;
    }

    private static EnterpriseSummaryDto Map(Enterprise e) => new(
        e.Id,
        e.Name,
        e.Slug,
        e.DefaultCurrency,
        e.Timezone,
        e.DefaultPaymentProvider,
        e.NotificationWebhookUrl,
        e.IsActive,
        e.AgentConfiguration is null ? null : new AgentConfigDto(
            e.AgentConfiguration.AgentName,
            e.AgentConfiguration.Persona,
            e.AgentConfiguration.SystemInstructions,
            e.AgentConfiguration.ModelName,
            e.AgentConfiguration.Temperature,
            e.AgentConfiguration.Language,
            e.AgentConfiguration.GreetingMessage,
            e.AgentConfiguration.BookingPolicy,
            e.AgentConfiguration.SuccessRedirectUrl,
            e.AgentConfiguration.CancelRedirectUrl),
        e.PaymentConfigs.Select(p => new PaymentConfigDto(
            p.Provider,
            p.IsEnabled,
            p.UseSandbox,
            !string.IsNullOrWhiteSpace(p.ProtectedCredentialsJson),
            !string.IsNullOrWhiteSpace(p.ProtectedWebhookSecret),
            p.ExternalWebhookId)).ToList());
}
