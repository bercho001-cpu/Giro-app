using System.Net;
using System.Security.Cryptography;
using System.Text;
using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Giro.Application.Tests.TestSupport;
using Giro.Domain.Entities;
using Giro.Domain.Enums;
using Giro.Domain.Events;
using Giro.Infrastructure;
using Giro.Infrastructure.Messaging;
using Giro.Infrastructure.Payments;
using Giro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Giro.Application.Tests.Infrastructure;

/// <summary>
/// Infrastructure layer tests aligned with Implementing Domain-Driven Design (Vaughn Vernon, 2013):
/// verifies Dependency Injection & cloud URL normalization (Neon/CloudAMQP), DataProtection secret
/// encryption, Anti-Corruption Layer payment gateway adapters, and Transactional Outbox persistence.
/// </summary>
public sealed class InfrastructureTests
{
    // ── Dependency Injection & Cloud Configuration ─────────────────────────

    [Fact]
    public void AddInfrastructure_NormalizesNeonDatabaseUrlAndCloudAmqpUri()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DATABASE_URL"] = "postgresql://neondb_owner:p%40ss@ep-test-pooler.us-east-2.aws.neon.tech/neondb?sslmode=require&channel_binding=require",
                ["RABBITMQ_URL"] = "amqps://user:pass@campbell.lmq.cloudamqp.com/user",
                ["PublicBaseUrl"] = "https://giro-api.onrender.com"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddInfrastructure(config);

        using var provider = services.BuildServiceProvider();
        var rmqOptions = provider.GetRequiredService<IOptions<RabbitMqOptions>>().Value;
        Assert.Equal("amqps://user:pass@campbell.lmq.cloudamqp.com/user", rmqOptions.Uri);

        var urlProvider = provider.GetRequiredService<IPublicUrlProvider>();
        Assert.Equal("https://giro-api.onrender.com", urlProvider.BaseUrl);

        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GiroDbContext>();
        var connStr = db.Database.GetConnectionString()!;
        Assert.Contains("ep-test-pooler.us-east-2.aws.neon.tech", connStr);
        Assert.Contains("Database=neondb", connStr);
        Assert.Contains("Username=neondb_owner", connStr);
        Assert.Contains("Password=p@ss", connStr);
        Assert.Contains("SSL Mode=Require", connStr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Channel Binding=Require", connStr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AddInfrastructure_UsesCloudAmqpUrlFallbackWhenRabbitMqUrlUnset()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Port=5432;Database=giro;Username=giro;Password=dev",
                ["CLOUDAMQP_URL"] = "amqps://alt:secret@host.cloudamqp.com/alt"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddInfrastructure(config);

        using var provider = services.BuildServiceProvider();
        var rmqOptions = provider.GetRequiredService<IOptions<RabbitMqOptions>>().Value;
        Assert.Equal("amqps://alt:secret@host.cloudamqp.com/alt", rmqOptions.Uri);
    }

    // ── DataProtection Secret Protector ────────────────────────────────────

    [Fact]
    public void SecretProtector_RoundTripsAndRejectsTamperedCiphertext()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Port=5432;Database=giro;Username=giro;Password=dev",
                ["DataProtection:PersistKeysToDatabase"] = "false"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddInfrastructure(config);

        using var provider = services.BuildServiceProvider();
        var protector = provider.GetRequiredService<ISecretProtector>();

        const string secret = "{\"secretKey\":\"sk_test_super_secret\"}";
        var encrypted = protector.Protect(secret);

        Assert.NotEqual(secret, encrypted);
        Assert.Equal(secret, protector.Unprotect(encrypted));
        Assert.ThrowsAny<Exception>(() => protector.Unprotect(encrypted + "tampered"));
    }

    // ── Transactional Outbox (GiroDbContext) ───────────────────────────────

    [Fact]
    public async Task GiroDbContext_SaveChangesAsync_PersistsDomainEventsToOutboxAndClearsEntities()
    {
        var options = new DbContextOptionsBuilder<GiroDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new GiroDbContext(options);
        var enterprise = new Enterprise("Vista", "vista");
        db.Enterprises.Add(enterprise);

        await db.SaveChangesAsync();

        Assert.Empty(enterprise.DomainEvents); // cleared atomically on save
        var outboxMsg = await db.OutboxMessages.SingleAsync();
        Assert.Equal("enterprise.created", outboxMsg.RoutingKey);
        Assert.Equal(typeof(EnterpriseCreatedEvent).FullName, outboxMsg.EventType);
        Assert.Contains("vista", outboxMsg.PayloadJson);
        Assert.Null(outboxMsg.ProcessedAtUtc);
        Assert.Null(outboxMsg.NextAttemptAtUtc);
        Assert.NotNull(db.DataProtectionKeys);
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 20)]
    [InlineData(3, 40)]
    [InlineData(6, 300)]
    [InlineData(10, 300)]
    public void OutboxPublisherWorker_CalculateBackoff_ScalesExponentiallyAndCapsAtFiveMinutes(int retryCount, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), OutboxPublisherWorker.CalculateBackoff(retryCount));
    }

    // ── Anti-Corruption Layer: StripePaymentGateway ────────────────────────

    [Fact]
    public async Task StripePaymentGateway_HandleWebhookAsync_MapsEventsAndEnforcesSignature()
    {
        var gateway = new StripePaymentGateway(new HttpClient());
        var orderId = Guid.NewGuid();
        var context = new PaymentGatewayContext(
            Guid.NewGuid(), "vista", PaymentProviderType.Stripe, true,
            "{\"secretKey\":\"sk_test\"}", "whsec_test", null);

        var completedBody = $$"""
            {
              "type": "checkout.session.completed",
              "data": { "object": { "id": "cs_1", "payment_intent": "pi_1", "client_reference_id": "{{orderId}}" } }
            }
            """;

        // Invalid signature rejected.
        var bad = await gateway.HandleWebhookAsync(context, new PaymentWebhookPayload(
            completedBody,
            new Dictionary<string, string> { ["Stripe-Signature"] = "t=1,v1=deadbeef" },
            new Dictionary<string, string>()));
        Assert.False(bad.IsValid);

        // Valid signature (including key rotation with multiple v1 entries + uppercase hex).
        var sigHeader = $"t=1735000000,v1=0000,v1={ComputeHmacHex("whsec_test", $"1735000000.{completedBody}").ToUpperInvariant()}";
        var approved = await gateway.HandleWebhookAsync(context, new PaymentWebhookPayload(
            completedBody,
            new Dictionary<string, string> { ["Stripe-Signature"] = sigHeader },
            new Dictionary<string, string>()));
        Assert.True(approved.IsValid);
        Assert.True(approved.ShouldProcess);
        Assert.Equal(PaymentStatus.Approved, approved.Status);
        Assert.Equal(orderId, approved.OrderId);
        Assert.Equal("cs_1", approved.ExternalReferenceId);
        Assert.Equal("pi_1", approved.ExternalTransactionId);

        // Expired -> Failed.
        var expiredBody = $$"""
            {
              "type": "checkout.session.expired",
              "data": { "object": { "id": "cs_2", "metadata": { "order_id": "{{orderId}}" } } }
            }
            """;
        var expiredSig = $"t=1735000001,v1={ComputeHmacHex("whsec_test", $"1735000001.{expiredBody}")}";
        var failed = await gateway.HandleWebhookAsync(context, new PaymentWebhookPayload(
            expiredBody,
            new Dictionary<string, string> { ["Stripe-Signature"] = expiredSig },
            new Dictionary<string, string>()));
        Assert.Equal(PaymentStatus.Failed, failed.Status);
        Assert.Equal(orderId, failed.OrderId);

        // Unrelated event -> ignored.
        var otherBody = """{"type":"customer.created","data":{"object":{}}}""";
        var otherSig = $"t=1735000002,v1={ComputeHmacHex("whsec_test", $"1735000002.{otherBody}")}";
        var ignored = await gateway.HandleWebhookAsync(context, new PaymentWebhookPayload(
            otherBody,
            new Dictionary<string, string> { ["Stripe-Signature"] = otherSig },
            new Dictionary<string, string>()));
        Assert.True(ignored.IsValid);
        Assert.False(ignored.ShouldProcess);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("t=123")]
    [InlineData("v1=abc")]
    public void StripePaymentGateway_VerifySignature_RejectsMalformedHeaders(string? header)
    {
        Assert.False(StripePaymentGateway.VerifySignature("{}", header, "whsec_secret"));
    }

    // ── Anti-Corruption Layer: MercadoPagoPaymentGateway ───────────────────

    [Fact]
    public async Task MercadoPagoPaymentGateway_HandleWebhookAsync_VerifiesSignatureAndLooksUpStatus()
    {
        var orderId = Guid.NewGuid();
        var stubHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $$"""{"status":"approved","external_reference":"{{orderId}}"}""",
                Encoding.UTF8,
                "application/json")
        });

        var gateway = new MercadoPagoPaymentGateway(new HttpClient(stubHandler));
        var context = new PaymentGatewayContext(
            Guid.NewGuid(), "sol", PaymentProviderType.MercadoPago, true,
            "{\"accessToken\":\"TEST-token\"}", "mp_secret", null);

        var body = """{"type":"payment","data":{"id":"42"}}""";

        // Bad signature short-circuits before making any outbound HTTP call.
        var bad = await gateway.HandleWebhookAsync(context, new PaymentWebhookPayload(
            body,
            new Dictionary<string, string> { ["x-signature"] = "ts=1,v1=wrong", ["x-request-id"] = "req-1" },
            new Dictionary<string, string>()));
        Assert.False(bad.IsValid);
        Assert.Equal(0, stubHandler.CallCount);

        // Valid signature calls authoritative Payments API and maps to Approved.
        var sig = ComputeHmacHex("mp_secret", "id:42;request-id:req-1;ts:1735000000;");
        var ok = await gateway.HandleWebhookAsync(context, new PaymentWebhookPayload(
            body,
            new Dictionary<string, string> { ["x-signature"] = $"ts=1735000000,v1={sig}", ["x-request-id"] = "req-1" },
            new Dictionary<string, string>()));
        Assert.True(ok.IsValid);
        Assert.True(ok.ShouldProcess);
        Assert.Equal(PaymentStatus.Approved, ok.Status);
        Assert.Equal(orderId, ok.OrderId);
        Assert.Equal("42", ok.ExternalTransactionId);
        Assert.Equal(1, stubHandler.CallCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ts=123")]
    [InlineData("v1=abc")]
    public void MercadoPagoPaymentGateway_VerifySignature_RejectsMalformedHeaders(string? header)
    {
        Assert.False(MercadoPagoPaymentGateway.VerifySignature("42", "req-1", header, "mp_secret"));
    }

    private static string ComputeHmacHex(string secret, string payload)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexStringLower(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }
}
