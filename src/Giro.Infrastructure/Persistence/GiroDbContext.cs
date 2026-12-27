using System.Text.Json;
using Giro.Application.Common.Interfaces;
using Giro.Domain.Common;
using Giro.Domain.Entities;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Giro.Infrastructure.Persistence;

public sealed class GiroDbContext(DbContextOptions<GiroDbContext> options) : DbContext(options), IGiroDbContext, IDataProtectionKeyContext
{
    public DbSet<Enterprise> Enterprises => Set<Enterprise>();
    public DbSet<AgentConfiguration> AgentConfigurations => Set<AgentConfiguration>();
    public DbSet<EnterprisePaymentConfig> EnterprisePaymentConfigs => Set<EnterprisePaymentConfig>();
    public DbSet<Offering> Offerings => Set<Offering>();
    public DbSet<ScheduleSlot> ScheduleSlots => Set<ScheduleSlot>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ConversationMessage> ConversationMessages => Set<ConversationMessage>();
    public DbSet<SaleOrder> SaleOrders => Set<SaleOrder>();
    public DbSet<SaleOrderItem> SaleOrderItems => Set<SaleOrderItem>();
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<PaymentTransaction> PaymentTransactions => Set<PaymentTransaction>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<ProcessedEvent> ProcessedEvents => Set<ProcessedEvent>();
    public DbSet<AppUser> AppUsers => Set<AppUser>();
    public DbSet<EnterpriseMembership> EnterpriseMemberships => Set<EnterpriseMembership>();
    public DbSet<EnterpriseInvitation> EnterpriseInvitations => Set<EnterpriseInvitation>();
    public DbSet<EnterpriseVerification> EnterpriseVerifications => Set<EnterpriseVerification>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(GiroDbContext).Assembly);
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        // Transactional Outbox: collect every domain event raised by tracked entities
        // and persist them inside the exact same database transaction.
        var domainEntities = ChangeTracker
            .Entries<Entity>()
            .Where(e => e.Entity.DomainEvents.Count > 0)
            .Select(e => e.Entity)
            .ToList();

        var events = domainEntities
            .SelectMany(e => e.DomainEvents)
            .ToList();

        foreach (var entity in domainEntities)
            entity.ClearDomainEvents();

        foreach (var domainEvent in events)
        {
            OutboxMessages.Add(new OutboxMessage
            {
                Id = domainEvent.EventId,
                EventType = domainEvent.GetType().FullName ?? domainEvent.GetType().Name,
                RoutingKey = domainEvent.RoutingKey,
                PayloadJson = JsonSerializer.Serialize(domainEvent, domainEvent.GetType()),
                OccurredAtUtc = domainEvent.OccurredAtUtc
            });
        }

        return await base.SaveChangesAsync(cancellationToken);
    }
}
