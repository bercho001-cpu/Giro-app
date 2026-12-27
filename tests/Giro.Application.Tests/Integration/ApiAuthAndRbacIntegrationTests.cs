using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Giro.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Giro.Application.Tests.Integration;

/// <summary>
/// Full HTTP pipeline integration tests exercising real ASP.NET Core JwtBearer RS256 validation,
/// Auth0-style claims, multi-tenant RBAC filters, employee invitation acceptance, and the
/// production verification gate — completely offline inside CI with zero external secrets.
/// </summary>
public sealed class ApiAuthAndRbacIntegrationTests
{
    [Fact]
    public async Task PublicHealth_IsOpen_AndSecuredRoutes_RejectMissingOrWrongAudienceJwt()
    {
        await using var factory = new GiroApiFactory();
        using var client = factory.CreateClient();

        // Public health check works without authentication.
        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        // Management routes require a valid JWT.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/enterprises")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/enterprises", new
        {
            name = "Blocked",
            slug = "blocked"
        })).StatusCode);

        // Token signed for a different audience must be rejected.
        var wrongAudToken = factory.IssueJwt("auth0|someone", "s@giro.test", "Someone", audience: "https://other-api");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", wrongAudToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task FullMultiTenantAuthFlow_EnforcesOwnershipStaffRbacAndProductionVerificationGate()
    {
        await using var factory = new GiroApiFactory();
        using var client = factory.CreateClient();

        var ownerToken = factory.IssueJwt("auth0|owner-1", "owner@giro.test", "Owner One");
        var empToken = factory.IssueJwt("google-oauth2|emp-1", "emp@giro.test", "Employee One");
        var intruderToken = factory.IssueJwt("auth0|bad-1", "bad@giro.test", "Intruder");
        var adminToken = factory.IssueJwt("auth0|platform-admin", "ops@giro.test", "Platform Ops");

        // 1. Owner auto-provisions and creates an enterprise (becomes PrimaryOwner).
        SetBearer(client, ownerToken);
        var meRes = await client.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.OK, meRes.StatusCode);

        var createEntRes = await client.PostAsJsonAsync("/api/enterprises", new
        {
            name = "Sol Hotel",
            slug = "sol-hotel",
            defaultCurrency = "USD",
            timezone = "America/Sao_Paulo",
            defaultPaymentProvider = "Stripe"
        });
        Assert.Equal(HttpStatusCode.Created, createEntRes.StatusCode);

        var ownerEnts = await client.GetFromJsonAsync<JsonElement>("/api/me/enterprises");
        Assert.Equal(1, ownerEnts.GetArrayLength());
        Assert.Equal("PrimaryOwner", ownerEnts[0].GetProperty("role").GetString());

        // 2. Owner invites employee as Staff.
        var inviteRes = await client.PostAsJsonAsync("/api/enterprises/sol-hotel/members/invitations", new
        {
            email = "emp@giro.test",
            role = "Staff"
        });
        Assert.Equal(HttpStatusCode.Created, inviteRes.StatusCode);
        var inviteJson = await inviteRes.Content.ReadFromJsonAsync<JsonElement>();
        var inviteToken = inviteJson.GetProperty("oneTimeToken").GetString()!;

        // 3. Intruder with mismatched email cannot accept invitation.
        SetBearer(client, intruderToken);
        var intruderAccept = await client.PostAsJsonAsync("/api/invitations/accept", new { token = inviteToken });
        Assert.Equal(HttpStatusCode.BadRequest, intruderAccept.StatusCode);

        // 4. Employee accepts invitation and gets Staff access.
        SetBearer(client, empToken);
        var empAccept = await client.PostAsJsonAsync("/api/invitations/accept", new { token = inviteToken });
        Assert.Equal(HttpStatusCode.OK, empAccept.StatusCode);

        // Staff CAN create offerings (CatalogWrite).
        var empOfferingRes = await client.PostAsJsonAsync("/api/enterprises/sol-hotel/offerings", new
        {
            type = "Hotel",
            sku = "ROOM-1",
            name = "Garden Room",
            description = "Quiet room",
            basePrice = 150,
            currency = "USD",
            requiresScheduling = true
        });
        Assert.Equal(HttpStatusCode.Created, empOfferingRes.StatusCode);

        // Staff CANNOT edit AI agent or configure payment providers.
        var empAgentRes = await client.PutAsJsonAsync("/api/enterprises/sol-hotel/agent", new
        {
            agentName = "Nope",
            persona = "p",
            systemInstructions = "s"
        });
        Assert.Equal(HttpStatusCode.Forbidden, empAgentRes.StatusCode);

        var empPaymentsRes = await client.PutAsJsonAsync("/api/enterprises/sol-hotel/payments", new
        {
            provider = "Stripe",
            isEnabled = true,
            useSandbox = true,
            credentials = new { secretKey = "sk_test_123" }
        });
        Assert.Equal(HttpStatusCode.Forbidden, empPaymentsRes.StatusCode);

        // 5. Production verification gate blocks live (non-sandbox) payments until approved.
        SetBearer(client, ownerToken);
        var liveBlocked = await client.PutAsJsonAsync("/api/enterprises/sol-hotel/payments", new
        {
            provider = "Stripe",
            isEnabled = true,
            useSandbox = false,
            credentials = new { secretKey = "sk_live_123" }
        });
        Assert.Equal(HttpStatusCode.Forbidden, liveBlocked.StatusCode);

        // Owner submits verification document and cannot self-approve.
        var submitVer = await client.PostAsJsonAsync("/api/enterprises/sol-hotel/verification", new
        {
            documentType = "EIN",
            documentNumberMasked = "**-***1234",
            documentFileUrl = "https://docs.example/ein.pdf"
        });
        Assert.Equal(HttpStatusCode.Created, submitVer.StatusCode);
        var verId = (await submitVer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var selfApprove = await client.PostAsJsonAsync($"/api/admin/verifications/{verId}/review", new { approve = true });
        Assert.Equal(HttpStatusCode.Forbidden, selfApprove.StatusCode);

        // Provision platform admin in DB and approve verification.
        SetBearer(client, adminToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/me")).StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<GiroDbContext>();
            var admin = await db.AppUsers.FirstAsync(u => u.ExternalSubjectId == "auth0|platform-admin");
            admin.GrantPlatformAdmin();
            await db.SaveChangesAsync();
        }

        var approvedRes = await client.PostAsJsonAsync($"/api/admin/verifications/{verId}/review", new { approve = true });
        Assert.Equal(HttpStatusCode.OK, approvedRes.StatusCode);

        // Owner can now enable live (non-sandbox) payments.
        SetBearer(client, ownerToken);
        var liveAllowed = await client.PutAsJsonAsync("/api/enterprises/sol-hotel/payments", new
        {
            provider = "Stripe",
            isEnabled = true,
            useSandbox = false,
            credentials = new { secretKey = "sk_live_123" }
        });
        Assert.Equal(HttpStatusCode.OK, liveAllowed.StatusCode);
    }

    private static void SetBearer(HttpClient client, string token) =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private sealed class GiroApiFactory : WebApplicationFactory<Program>
    {
        private const string TestDomain = "test-tenant.us.auth0.com";
        private const string TestIssuer = $"https://{TestDomain}/";
        private const string TestAudience = "https://giro-test-api";

        private readonly RSA _rsa = RSA.Create(2048);
        private readonly string _dbName = $"giro-it-{Guid.NewGuid():N}";
        private readonly RsaSecurityKey _signingKey;

        public GiroApiFactory()
        {
            _signingKey = new RsaSecurityKey(_rsa) { KeyId = "giro-test-kid" };
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Auth:Enabled", "true");
            builder.UseSetting("Auth0:Domain", TestDomain);
            builder.UseSetting("Auth0:Audience", TestAudience);
            builder.UseSetting("Verification:RequireForProduction", "true");
            builder.UseSetting("Database:AutoEnsureCreated", "false");
            builder.UseSetting("Database:AutoMigrate", "false");
            builder.UseSetting("DataProtection:PersistKeysToDatabase", "false");
            builder.UseSetting("Features:EnableApiDocs", "false");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=localhost;Database=unused;Username=u;Password=p");

            builder.ConfigureTestServices(services =>
            {
                // Disable background workers (RabbitMQ / Outbox / Sweeper) for deterministic HTTP tests.
                services.RemoveAll<IHostedService>();

                // Swap Npgsql GiroDbContext for isolated InMemory database.
                services.RemoveAll<DbContextOptions<GiroDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<GiroDbContext>>();
                services.AddDbContext<GiroDbContext>(options => options.UseInMemoryDatabase(_dbName));

                // Validate real RS256 JWTs locally without calling Auth0 over the network.
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    options.Authority = null;
                    options.MetadataAddress = string.Empty;
                    options.ConfigurationManager = null;
                    options.Configuration = new OpenIdConnectConfiguration { Issuer = TestIssuer };
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = TestIssuer,
                        ValidateAudience = true,
                        ValidAudience = TestAudience,
                        ValidateLifetime = true,
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = _signingKey,
                        NameClaimType = ClaimTypes.NameIdentifier
                    };
                });
            });
        }

        public string IssueJwt(string subject, string email, string name, string? audience = null)
        {
            var credentials = new SigningCredentials(_signingKey, SecurityAlgorithms.RsaSha256);
            var claims = new[]
            {
                new Claim("sub", subject),
                new Claim("email", email),
                new Claim("name", name)
            };

            var token = new JwtSecurityToken(
                issuer: TestIssuer,
                audience: audience ?? TestAudience,
                claims: claims,
                notBefore: DateTime.UtcNow.AddMinutes(-1),
                expires: DateTime.UtcNow.AddHours(1),
                signingCredentials: credentials);

            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                _rsa.Dispose();
        }
    }
}
