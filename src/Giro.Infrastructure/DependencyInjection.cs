using Giro.Application.Common.Interfaces;
using Giro.Infrastructure.AI;
using Giro.Infrastructure.Messaging;
using Giro.Infrastructure.Payments;
using Giro.Infrastructure.Persistence;
using Giro.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Giro.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");

        services.AddDbContext<GiroDbContext>(options =>
            options.UseNpgsql(connectionString, npgsql =>
                npgsql.EnableRetryOnFailure(maxRetryCount: 5)));

        services.AddScoped<IGiroDbContext>(sp => sp.GetRequiredService<GiroDbContext>());

        services.AddDataProtection();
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
        services.AddSingleton<RabbitMqConnectionProvider>();
        services.AddHostedService<OutboxPublisherWorker>();
        services.AddHostedService<RabbitMqEventConsumerWorker>();

        return services;
    }
}
