using Giro.Application.Common.Interfaces;
using Giro.Application.EventHandlers;
using Giro.Application.Features.Agent;
using Giro.Application.Features.Enterprises;
using Giro.Application.Features.Identity;
using Giro.Application.Features.Offerings;
using Giro.Application.Features.Sales;
using Giro.Domain.Events;
using Microsoft.Extensions.DependencyInjection;

namespace Giro.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddScoped<EnterpriseService>();
        services.AddScoped<IdentityAndMembershipService>();
        services.AddScoped<OfferingService>();
        services.AddScoped<SalesWorkflowService>();
        services.AddScoped<ExpiredOrderService>();
        services.AddScoped<PaymentWebhookService>();
        services.AddScoped<AgentChatService>();

        services.AddScoped<IIntegrationEventHandler<OrderCreatedEvent>, OrderCreatedEventHandler>();
        services.AddScoped<IIntegrationEventHandler<PaymentApprovedEvent>, PaymentApprovedEventHandler>();
        services.AddScoped<IIntegrationEventHandler<PaymentFailedEvent>, PaymentFailedEventHandler>();

        return services;
    }
}
