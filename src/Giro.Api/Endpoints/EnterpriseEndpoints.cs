using Giro.Api.Security;
using Giro.Application.Features.Enterprises;
using Giro.Application.Features.Identity;
using Giro.Domain.Enums;

namespace Giro.Api.Endpoints;

public static class EnterpriseEndpoints
{
    public static IEndpointRouteBuilder MapEnterpriseEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/enterprises").WithTags("Enterprises");

        group.MapPost("/", async (
            HttpContext http,
            IConfiguration config,
            CreateEnterpriseRequest request,
            EnterpriseService service,
            IdentityAndMembershipService identity,
            CancellationToken ct) =>
        {
            var authEnabled = config.GetValue("Auth:Enabled", false);
            var claims = Auth0ClaimsHelper.GetClaims(http.User);

            if (authEnabled && claims is null)
                return Results.Unauthorized();

            var result = claims is not null
                ? await identity.CreateEnterpriseWithOwnerAsync(claims.SubjectId, claims.Email, claims.FullName, request, ct)
                : await service.CreateAsync(request, ct);

            return result.IsSuccess
                ? Results.Created($"/api/enterprises/{result.Value!.Slug}", result.Value)
                : Results.Conflict(new { error = result.Error });
        })
        .WithSummary("Register a new enterprise tenant (creator becomes PrimaryOwner when Auth0 is enabled)");

        group.MapGet("/", async (
            HttpContext http,
            IConfiguration config,
            EnterpriseService service,
            IdentityAndMembershipService identity,
            CancellationToken ct) =>
        {
            if (config.GetValue("Auth:Enabled", false))
            {
                var claims = Auth0ClaimsHelper.GetClaims(http.User);
                if (claims is null)
                    return Results.Unauthorized();

                var mine = await identity.ListMyEnterprisesAsync(claims.SubjectId, ct);
                return Results.Ok(mine.Value);
            }

            var result = await service.ListAsync(ct);
            return Results.Ok(result.Value);
        })
        .WithSummary("List enterprises (scoped to caller memberships when Auth0 is enabled)");

        group.MapGet("/{slug}", async (string slug, EnterpriseService service, CancellationToken ct) =>
        {
            var result = await service.GetBySlugAsync(slug, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.NotFound(new { error = result.Error });
        })
        .RequireEnterprisePermission(EnterprisePermission.OrdersRead)
        .WithSummary("Get an enterprise profile, agent configuration, and enabled payment providers");

        group.MapPut("/{slug}/agent", async (string slug, ConfigureAgentRequest request, EnterpriseService service, CancellationToken ct) =>
        {
            var result = await service.ConfigureAgentAsync(slug, request, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.BadRequest(new { error = result.Error });
        })
        .RequireEnterprisePermission(EnterprisePermission.AgentWrite)
        .WithSummary("Customize the enterprise's Gemini AI Studio agent persona, instructions, model, and policies");

        group.MapPut("/{slug}/payments", async (
            string slug,
            ConfigurePaymentProviderRequest request,
            IConfiguration config,
            EnterpriseService service,
            IdentityAndMembershipService identity,
            CancellationToken ct) =>
        {
            if (!request.UseSandbox && config.GetValue("Verification:RequireForProduction", false))
            {
                var verified = await identity.IsEnterpriseSlugVerifiedAsync(slug, ct);
                if (!verified)
                {
                    return Results.Problem(
                        statusCode: StatusCodes.Status403Forbidden,
                        title: "Enterprise Verification Required",
                        detail: "Enterprise documents must be approved before enabling live (non-sandbox) payment credentials.");
                }
            }

            var result = await service.ConfigurePaymentProviderAsync(slug, request, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.BadRequest(new { error = result.Error });
        })
        .RequireEnterprisePermission(EnterprisePermission.PaymentsWrite)
        .WithSummary("Configure Stripe, MercadoPago, or PayPal credentials for an enterprise (encrypted at rest)");

        return app;
    }
}
