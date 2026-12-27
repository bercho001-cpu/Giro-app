using Giro.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Giro.Infrastructure.Persistence.Configurations;

public sealed class EnterpriseConfiguration : IEntityTypeConfiguration<Enterprise>
{
    public void Configure(EntityTypeBuilder<Enterprise> builder)
    {
        builder.ToTable("enterprises");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Name).HasMaxLength(200).IsRequired();
        builder.Property(e => e.Slug).HasMaxLength(100).IsRequired();
        builder.HasIndex(e => e.Slug).IsUnique();
        builder.Property(e => e.DefaultCurrency).HasMaxLength(10).IsRequired();
        builder.Property(e => e.Timezone).HasMaxLength(100).IsRequired();
        builder.Property(e => e.DefaultPaymentProvider).HasConversion<string>().HasMaxLength(40);
        builder.Property(e => e.NotificationWebhookUrl).HasMaxLength(1000);

        builder.HasOne(e => e.AgentConfiguration)
            .WithOne()
            .HasForeignKey<AgentConfiguration>(a => a.EnterpriseId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(e => e.Offerings)
            .WithOne()
            .HasForeignKey(o => o.EnterpriseId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(e => e.PaymentConfigs)
            .WithOne()
            .HasForeignKey(p => p.EnterpriseId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class AgentConfigurationEntityConfiguration : IEntityTypeConfiguration<AgentConfiguration>
{
    public void Configure(EntityTypeBuilder<AgentConfiguration> builder)
    {
        builder.ToTable("agent_configurations");
        builder.HasKey(a => a.Id);
        builder.HasIndex(a => a.EnterpriseId).IsUnique();
        builder.Property(a => a.AgentName).HasMaxLength(150).IsRequired();
        builder.Property(a => a.Persona).HasMaxLength(2000);
        builder.Property(a => a.SystemInstructions).HasMaxLength(8000);
        builder.Property(a => a.ModelName).HasMaxLength(100).IsRequired();
        builder.Property(a => a.Language).HasMaxLength(20).IsRequired();
        builder.Property(a => a.GreetingMessage).HasMaxLength(1000);
        builder.Property(a => a.BookingPolicy).HasMaxLength(2000);
        builder.Property(a => a.SuccessRedirectUrl).HasMaxLength(1000);
        builder.Property(a => a.CancelRedirectUrl).HasMaxLength(1000);
    }
}

public sealed class EnterprisePaymentConfigConfiguration : IEntityTypeConfiguration<EnterprisePaymentConfig>
{
    public void Configure(EntityTypeBuilder<EnterprisePaymentConfig> builder)
    {
        builder.ToTable("enterprise_payment_configs");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Provider).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.HasIndex(p => new { p.EnterpriseId, p.Provider }).IsUnique();
        builder.Property(p => p.ProtectedCredentialsJson).IsRequired();
        builder.Property(p => p.ExternalWebhookId).HasMaxLength(200);
    }
}

public sealed class OfferingConfiguration : IEntityTypeConfiguration<Offering>
{
    public void Configure(EntityTypeBuilder<Offering> builder)
    {
        builder.ToTable("offerings");
        builder.HasKey(o => o.Id);
        builder.Property(o => o.Type).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(o => o.Sku).HasMaxLength(80).IsRequired();
        builder.HasIndex(o => new { o.EnterpriseId, o.Sku }).IsUnique();
        builder.Property(o => o.Name).HasMaxLength(250).IsRequired();
        builder.Property(o => o.Description).HasMaxLength(4000);
        builder.Property(o => o.BasePrice).HasPrecision(18, 2);
        builder.Property(o => o.Currency).HasMaxLength(10).IsRequired();
        builder.Property(o => o.CustomAttributesJson).HasColumnType("jsonb").IsRequired();
        builder.Property(o => o.ImageUrl).HasMaxLength(1000);

        builder.HasMany(o => o.ScheduleSlots)
            .WithOne()
            .HasForeignKey(s => s.OfferingId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class ScheduleSlotConfiguration : IEntityTypeConfiguration<ScheduleSlot>
{
    public void Configure(EntityTypeBuilder<ScheduleSlot> builder)
    {
        builder.ToTable("schedule_slots");
        builder.HasKey(s => s.Id);
        builder.HasIndex(s => new { s.OfferingId, s.StartAtUtc, s.EndAtUtc });
        builder.Property(s => s.PriceOverride).HasPrecision(18, 2);
        builder.Property(s => s.Label).HasMaxLength(200);
        // Optimistic concurrency via PostgreSQL xmin system column to prevent overbooking.
        builder.Property<uint>("xmin")
            .HasColumnType("xid")
            .ValueGeneratedOnAddOrUpdate()
            .IsConcurrencyToken();
    }
}

public sealed class ConversationConfiguration : IEntityTypeConfiguration<Conversation>
{
    public void Configure(EntityTypeBuilder<Conversation> builder)
    {
        builder.ToTable("conversations");
        builder.HasKey(c => c.Id);
        builder.HasIndex(c => new { c.EnterpriseId, c.CreatedAtUtc });
        builder.Property(c => c.CustomerName).HasMaxLength(200);
        builder.Property(c => c.CustomerEmail).HasMaxLength(250);
        builder.Property(c => c.ExternalChannelId).HasMaxLength(200);

        builder.HasMany(c => c.Messages)
            .WithOne()
            .HasForeignKey(m => m.ConversationId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class ConversationMessageConfiguration : IEntityTypeConfiguration<ConversationMessage>
{
    public void Configure(EntityTypeBuilder<ConversationMessage> builder)
    {
        builder.ToTable("conversation_messages");
        builder.HasKey(m => m.Id);
        builder.HasIndex(m => new { m.ConversationId, m.CreatedAtUtc });
        builder.Property(m => m.Role).HasMaxLength(30).IsRequired();
        builder.Property(m => m.ToolName).HasMaxLength(100);
    }
}

public sealed class SaleOrderConfiguration : IEntityTypeConfiguration<SaleOrder>
{
    public void Configure(EntityTypeBuilder<SaleOrder> builder)
    {
        builder.ToTable("sale_orders");
        builder.HasKey(o => o.Id);
        builder.HasIndex(o => new { o.EnterpriseId, o.CreatedAtUtc });
        builder.HasIndex(o => new { o.Status, o.ExpiresAtUtc });
        builder.Property(o => o.CustomerName).HasMaxLength(200).IsRequired();
        builder.Property(o => o.CustomerEmail).HasMaxLength(250).IsRequired();
        builder.Property(o => o.CustomerPhone).HasMaxLength(60);
        builder.Property(o => o.Currency).HasMaxLength(10).IsRequired();
        builder.Property(o => o.TotalAmount).HasPrecision(18, 2);
        builder.Property(o => o.Status).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(o => o.PaymentProvider).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(o => o.CheckoutUrl).HasMaxLength(2000);
        builder.Property(o => o.Notes).HasMaxLength(2000);

        builder.HasMany(o => o.Items)
            .WithOne()
            .HasForeignKey(i => i.OrderId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(o => o.Bookings)
            .WithOne()
            .HasForeignKey(b => b.OrderId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(o => o.Payments)
            .WithOne()
            .HasForeignKey(p => p.OrderId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class SaleOrderItemConfiguration : IEntityTypeConfiguration<SaleOrderItem>
{
    public void Configure(EntityTypeBuilder<SaleOrderItem> builder)
    {
        builder.ToTable("sale_order_items");
        builder.HasKey(i => i.Id);
        builder.Property(i => i.OfferingName).HasMaxLength(250).IsRequired();
        builder.Property(i => i.UnitPrice).HasPrecision(18, 2);
        builder.Property(i => i.LineTotal).HasPrecision(18, 2);
        builder.Property(i => i.SelectedOptionsJson).HasColumnType("jsonb").IsRequired();
    }
}

public sealed class BookingConfiguration : IEntityTypeConfiguration<Booking>
{
    public void Configure(EntityTypeBuilder<Booking> builder)
    {
        builder.ToTable("bookings");
        builder.HasKey(b => b.Id);
        builder.HasIndex(b => new { b.EnterpriseId, b.StartAtUtc });
        builder.Property(b => b.CustomerName).HasMaxLength(200).IsRequired();
        builder.Property(b => b.CustomerEmail).HasMaxLength(250).IsRequired();
        builder.Property(b => b.Status).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(b => b.MetadataJson).HasColumnType("jsonb").IsRequired();
    }
}

public sealed class PaymentTransactionConfiguration : IEntityTypeConfiguration<PaymentTransaction>
{
    public void Configure(EntityTypeBuilder<PaymentTransaction> builder)
    {
        builder.ToTable("payment_transactions");
        builder.HasKey(p => p.Id);
        builder.HasIndex(p => new { p.EnterpriseId, p.Provider, p.ExternalReferenceId });
        builder.Property(p => p.Provider).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(p => p.Status).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(p => p.Amount).HasPrecision(18, 2);
        builder.Property(p => p.Currency).HasMaxLength(10).IsRequired();
        builder.Property(p => p.ExternalReferenceId).HasMaxLength(250).IsRequired();
        builder.Property(p => p.ExternalTransactionId).HasMaxLength(250);
        builder.Property(p => p.CheckoutUrl).HasMaxLength(2000).IsRequired();
        builder.Property(p => p.FailureReason).HasMaxLength(1000);
    }
}

public sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("outbox_messages");
        builder.HasKey(m => m.Id);
        builder.HasIndex(m => new { m.ProcessedAtUtc, m.NextAttemptAtUtc, m.OccurredAtUtc });
        builder.Property(m => m.EventType).HasMaxLength(300).IsRequired();
        builder.Property(m => m.RoutingKey).HasMaxLength(150).IsRequired();
        builder.Property(m => m.PayloadJson).HasColumnType("jsonb").IsRequired();
        builder.Property(m => m.Error).HasMaxLength(2000);
    }
}

public sealed class ProcessedEventConfiguration : IEntityTypeConfiguration<ProcessedEvent>
{
    public void Configure(EntityTypeBuilder<ProcessedEvent> builder)
    {
        builder.ToTable("processed_events");
        builder.HasKey(e => e.EventId);
        builder.Property(e => e.EventType).HasMaxLength(300).IsRequired();
    }
}

public sealed class AppUserConfiguration : IEntityTypeConfiguration<AppUser>
{
    public void Configure(EntityTypeBuilder<AppUser> builder)
    {
        builder.ToTable("app_users");
        builder.HasKey(u => u.Id);
        builder.Property(u => u.ExternalSubjectId).HasMaxLength(200).IsRequired();
        builder.HasIndex(u => u.ExternalSubjectId).IsUnique();
        builder.Property(u => u.Email).HasMaxLength(250).IsRequired();
        builder.HasIndex(u => u.Email);
        builder.Property(u => u.FullName).HasMaxLength(200).IsRequired();
    }
}

public sealed class EnterpriseMembershipConfiguration : IEntityTypeConfiguration<EnterpriseMembership>
{
    public void Configure(EntityTypeBuilder<EnterpriseMembership> builder)
    {
        builder.ToTable("enterprise_memberships");
        builder.HasKey(m => m.Id);
        builder.HasIndex(m => new { m.EnterpriseId, m.UserId }).IsUnique();
        builder.HasIndex(m => m.UserId);
        builder.Property(m => m.Role).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(m => m.Status).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(m => m.OwnershipPercentage).HasPrecision(5, 2);
        builder.Property(m => m.AdditionalPermissions).HasConversion<int>();
        builder.Property(m => m.RevokedPermissions).HasConversion<int>();
    }
}

public sealed class EnterpriseInvitationConfiguration : IEntityTypeConfiguration<EnterpriseInvitation>
{
    public void Configure(EntityTypeBuilder<EnterpriseInvitation> builder)
    {
        builder.ToTable("enterprise_invitations");
        builder.HasKey(i => i.Id);
        builder.Property(i => i.Email).HasMaxLength(250).IsRequired();
        builder.Property(i => i.Role).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(i => i.OwnershipPercentage).HasPrecision(5, 2);
        builder.Property(i => i.TokenHash).HasMaxLength(128).IsRequired();
        builder.HasIndex(i => i.TokenHash).IsUnique();
        builder.HasIndex(i => new { i.EnterpriseId, i.Email });
    }
}

public sealed class EnterpriseVerificationConfiguration : IEntityTypeConfiguration<EnterpriseVerification>
{
    public void Configure(EntityTypeBuilder<EnterpriseVerification> builder)
    {
        builder.ToTable("enterprise_verifications");
        builder.HasKey(v => v.Id);
        builder.HasIndex(v => new { v.EnterpriseId, v.Status });
        builder.Property(v => v.DocumentType).HasMaxLength(80).IsRequired();
        builder.Property(v => v.DocumentNumberMasked).HasMaxLength(100).IsRequired();
        builder.Property(v => v.DocumentFileUrl).HasMaxLength(1000).IsRequired();
        builder.Property(v => v.Status).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(v => v.RejectionReason).HasMaxLength(1000);
    }
}
