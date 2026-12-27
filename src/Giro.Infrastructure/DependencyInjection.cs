using Giro.Application.Common.Interfaces;
using Giro.Infrastructure.AI;
using Giro.Infrastructure.Messaging;
using Giro.Infrastructure.Payments;
using Giro.Infrastructure.Persistence;
using Giro.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Giro.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var rawConnectionString = !string.IsNullOrWhiteSpace(configuration["DATABASE_URL"])
            ? configuration["DATABASE_URL"]
            : configuration.GetConnectionString("DefaultConnection");

        if (string.IsNullOrWhiteSpace(rawConnectionString))
            throw new InvalidOperationException("ConnectionStrings:DefaultConnection or DATABASE_URL is not configured.");

        var connectionString = NormalizePostgresConnectionString(rawConnectionString);

        services.AddDbContext<GiroDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.EnableRetryOnFailure(maxRetryCount: 5)));

        services.AddScoped<IGiroDbContext>(sp => sp.GetRequiredService<GiroDbContext>());

        var dataProtection = services.AddDataProtection()
            .SetApplicationName("Giro");

        if (configuration.GetValue("DataProtection:PersistKeysToDatabase", true))
            dataProtection.PersistKeysToDbContext<GiroDbContext>();

        services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();
        services.AddSingleton<IPublicUrlProvider, PublicUrlProvider>();

        // Gemini AI Studio (Free tier supported via v1beta generateContent).
        services.Configure<GeminiOptions>(configuration.GetSection(GeminiOptions.SectionName));
        services.AddHttpClient<IAIAgentClient, GeminiAgentClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(60);
        });

        // Multi-provider payment gateways (thread-safe per-enterprise credentials).
        services.AddHttpClient<StripePaymentGateway>(c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddHttpClient<MercadoPagoPaymentGateway>(c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddHttpClient<PayPalPaymentGateway>(c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddScoped<IPaymentGateway>(sp => sp.GetRequiredService<StripePaymentGateway>());
        services.AddScoped<IPaymentGateway>(sp => sp.GetRequiredService<MercadoPagoPaymentGateway>());
        services.AddScoped<IPaymentGateway>(sp => sp.GetRequiredService<PayPalPaymentGateway>());
        services.AddScoped<IPaymentGatewayResolver, PaymentGatewayResolver>();

        // Outgoing webhook notifications to enterprises.
        services.AddHttpClient<INotificationDispatcher, WebhookNotificationDispatcher>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(15);
        });

        // RabbitMQ + transactional Outbox publisher & event consumer workers.
        services.Configure<RabbitMqOptions>(configuration.GetSection(RabbitMqOptions.SectionName));
        services.PostConfigure<RabbitMqOptions>(options =>
        {
            if (string.IsNullOrWhiteSpace(options.Uri))
            {
                var envUri = configuration["RABBITMQ_URL"] ?? configuration["CLOUDAMQP_URL"];
                if (!string.IsNullOrWhiteSpace(envUri))
                    options.Uri = envUri.Trim();
            }
        });
        services.AddSingleton<RabbitMqConnectionProvider>();
        services.AddHostedService<OutboxPublisherWorker>();
        services.AddHostedService<RabbitMqEventConsumerWorker>();
        services.AddHostedService<ExpiredOrderSweeperWorker>();

        return services;
    }

    private static string NormalizePostgresConnectionString(string raw)
    {
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        var uri = new Uri(trimmed);
        var userInfo = uri.UserInfo.Split(':', 2);

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.IsDefaultPort ? 5432 : uri.Port,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
            Username = userInfo.Length > 0 ? Uri.UnescapeDataString(userInfo[0]) : string.Empty,
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty,
            SslMode = SslMode.Require
        };

        if (!string.IsNullOrEmpty(uri.Query))
        {
            var query = uri.Query.TrimStart('?');
            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length != 2)
                    continue;

                var key = Uri.UnescapeDataString(kv[0]).ToLowerInvariant();
                var value = Uri.UnescapeDataString(kv[1]).ToLowerInvariant();

                if (key == "sslmode")
                {
                    builder.SslMode = value switch
                    {
                        "disable" => SslMode.Disable,
                        "allow" => SslMode.Allow,
                        "prefer" => SslMode.Prefer,
                        "require" => SslMode.Require,
                        "verify-ca" => SslMode.VerifyCA,
                        "verify-full" => SslMode.VerifyFull,
                        _ => builder.SslMode
                    };
                }
                else if (key == "channel_binding")
                {
                    builder.ChannelBinding = value switch
                    {
                        "disable" => ChannelBinding.Disable,
                        "prefer" => ChannelBinding.Prefer,
                        "require" => ChannelBinding.Require,
                        _ => builder.ChannelBinding
                    };
                }
            }
        }

        return builder.ConnectionString;
    }
}
