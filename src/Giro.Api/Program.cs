using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Giro.Api.Endpoints;
using Giro.Api.Middleware;
using Giro.Application;
using Giro.Infrastructure;
using Giro.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();

var authEnabled = builder.Configuration.GetValue("Auth:Enabled", false);
if (authEnabled)
{
    var auth0Domain = builder.Configuration["Auth0:Domain"];
    var auth0Audience = builder.Configuration["Auth0:Audience"];

    if (string.IsNullOrWhiteSpace(auth0Domain) || string.IsNullOrWhiteSpace(auth0Audience))
        throw new InvalidOperationException("Auth:Enabled is true, so Auth0:Domain and Auth0:Audience must be configured.");

    var normalizedDomain = auth0Domain.Trim().TrimEnd('/');
    var authority = normalizedDomain.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        ? $"{normalizedDomain}/"
        : $"https://{normalizedDomain}/";

    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.Authority = authority;
            options.Audience = auth0Audience.Trim();
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = authority,
                ValidateAudience = true,
                ValidAudience = auth0Audience.Trim(),
                ValidateLifetime = true,
                NameClaimType = ClaimTypes.NameIdentifier
            };
        });
    builder.Services.AddAuthorization();
}

var agentChatPermitLimit = builder.Configuration.GetValue("RateLimiting:AgentChatPermitLimit", 20);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("agent-chat", httpContext =>
    {
        var slug = httpContext.Request.RouteValues["slug"]?.ToString()?.ToLowerInvariant() ?? "global";
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"{slug}:{ip}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = agentChatPermitLimit,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);

var app = builder.Build();

app.UseExceptionHandler();
app.UseRateLimiter();
if (authEnabled)
{
    app.UseAuthentication();
    app.UseAuthorization();
}

var enableApiDocs = app.Environment.IsDevelopment()
    || app.Configuration.GetValue<bool>("Features:EnableApiDocs");

if (enableApiDocs)
{
    app.MapOpenApi();
    app.MapScalarApiReference(options =>
    {
        options.WithTitle("Giro — Event-Driven AI Sales & Booking API");
    });
}

var autoEnsureDatabase = app.Environment.IsDevelopment()
    || app.Configuration.GetValue<bool>("Database:AutoEnsureCreated");

if (autoEnsureDatabase)
{
    // Ensure PostgreSQL schema is ready on startup (dev / fresh cloud DB).
    await EnsureDatabaseCreatedAsync(app);
}

app.MapHealthChecks("/health");
app.MapGet("/", () => Results.Ok(new
{
    service = "Giro API",
    description = "Event-driven multi-enterprise AI sales & booking representative powered by Gemini AI Studio",
    docs = "/scalar/v1",
    health = "/health"
}));

app.MapEnterpriseEndpoints();
app.MapIdentityEndpoints();
app.MapOfferingEndpoints();
app.MapAgentChatEndpoints();
app.MapOrderEndpoints();
app.MapPaymentWebhookEndpoints();

app.Run();

static async Task EnsureDatabaseCreatedAsync(WebApplication app)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<GiroDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");

    for (var attempt = 1; attempt <= 5; attempt++)
    {
        try
        {
            if (app.Configuration.GetValue("Database:AutoMigrate", false) && db.Database.GetMigrations().Any())
            {
                await db.Database.MigrateAsync();
            }
            else
            {
                await db.Database.EnsureCreatedAsync();
            }

            if (db.Database.IsNpgsql())
            {
                // Idempotent patch for databases originally provisioned before these columns/tables existed.
                await db.Database.ExecuteSqlRawAsync("""
                    CREATE TABLE IF NOT EXISTS "DataProtectionKeys" (
                        "Id" integer GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                        "FriendlyName" text NULL,
                        "Xml" text NULL
                    );
                    ALTER TABLE sale_orders ADD COLUMN IF NOT EXISTS "ExpiresAtUtc" timestamp with time zone NULL;
                    ALTER TABLE outbox_messages ADD COLUMN IF NOT EXISTS "NextAttemptAtUtc" timestamp with time zone NULL;
                    CREATE INDEX IF NOT EXISTS "IX_sale_orders_Status_ExpiresAtUtc"
                        ON sale_orders ("Status", "ExpiresAtUtc");
                    CREATE INDEX IF NOT EXISTS "IX_outbox_messages_ProcessedAtUtc_NextAttemptAtUtc_OccurredAtUtc"
                        ON outbox_messages ("ProcessedAtUtc", "NextAttemptAtUtc", "OccurredAtUtc");

                    CREATE TABLE IF NOT EXISTS app_users (
                        "Id" uuid PRIMARY KEY,
                        "ExternalSubjectId" character varying(200) NOT NULL,
                        "Email" character varying(250) NOT NULL,
                        "FullName" character varying(200) NOT NULL,
                        "IsActive" boolean NOT NULL,
                        "IsPlatformAdmin" boolean NOT NULL,
                        "CreatedAtUtc" timestamp with time zone NOT NULL,
                        "UpdatedAtUtc" timestamp with time zone NOT NULL
                    );
                    CREATE UNIQUE INDEX IF NOT EXISTS "IX_app_users_ExternalSubjectId" ON app_users ("ExternalSubjectId");
                    CREATE INDEX IF NOT EXISTS "IX_app_users_Email" ON app_users ("Email");

                    CREATE TABLE IF NOT EXISTS enterprise_memberships (
                        "Id" uuid PRIMARY KEY,
                        "EnterpriseId" uuid NOT NULL,
                        "UserId" uuid NOT NULL,
                        "Role" character varying(40) NOT NULL,
                        "OwnershipPercentage" numeric(5,2) NULL,
                        "Status" character varying(40) NOT NULL,
                        "AdditionalPermissions" integer NOT NULL,
                        "RevokedPermissions" integer NOT NULL,
                        "CreatedAtUtc" timestamp with time zone NOT NULL,
                        "UpdatedAtUtc" timestamp with time zone NOT NULL
                    );
                    CREATE UNIQUE INDEX IF NOT EXISTS "IX_enterprise_memberships_EnterpriseId_UserId" ON enterprise_memberships ("EnterpriseId", "UserId");
                    CREATE INDEX IF NOT EXISTS "IX_enterprise_memberships_UserId" ON enterprise_memberships ("UserId");

                    CREATE TABLE IF NOT EXISTS enterprise_invitations (
                        "Id" uuid PRIMARY KEY,
                        "EnterpriseId" uuid NOT NULL,
                        "Email" character varying(250) NOT NULL,
                        "Role" character varying(40) NOT NULL,
                        "OwnershipPercentage" numeric(5,2) NULL,
                        "TokenHash" character varying(128) NOT NULL,
                        "InvitedByUserId" uuid NOT NULL,
                        "ExpiresAtUtc" timestamp with time zone NOT NULL,
                        "AcceptedAtUtc" timestamp with time zone NULL,
                        "AcceptedByUserId" uuid NULL,
                        "CreatedAtUtc" timestamp with time zone NOT NULL,
                        "UpdatedAtUtc" timestamp with time zone NOT NULL
                    );
                    CREATE UNIQUE INDEX IF NOT EXISTS "IX_enterprise_invitations_TokenHash" ON enterprise_invitations ("TokenHash");
                    CREATE INDEX IF NOT EXISTS "IX_enterprise_invitations_EnterpriseId_Email" ON enterprise_invitations ("EnterpriseId", "Email");

                    CREATE TABLE IF NOT EXISTS enterprise_verifications (
                        "Id" uuid PRIMARY KEY,
                        "EnterpriseId" uuid NOT NULL,
                        "SubmittedByUserId" uuid NOT NULL,
                        "DocumentType" character varying(80) NOT NULL,
                        "DocumentNumberMasked" character varying(100) NOT NULL,
                        "DocumentFileUrl" character varying(1000) NOT NULL,
                        "Status" character varying(40) NOT NULL,
                        "ReviewedByUserId" uuid NULL,
                        "ReviewedAtUtc" timestamp with time zone NULL,
                        "RejectionReason" character varying(1000) NULL,
                        "CreatedAtUtc" timestamp with time zone NOT NULL,
                        "UpdatedAtUtc" timestamp with time zone NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS "IX_enterprise_verifications_EnterpriseId_Status" ON enterprise_verifications ("EnterpriseId", "Status");
                    """);
            }

            logger.LogInformation("Database schema verified.");
            return;
        }
        catch (Exception ex) when (attempt < 5)
        {
            logger.LogWarning(ex, "Database not ready yet (attempt {Attempt}/5); retrying in 3s...", attempt);
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
    }
}

public partial class Program { }
