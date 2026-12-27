using System.Security.Claims;
using Giro.Application.Features.Identity;
using Giro.Domain.Enums;

namespace Giro.Api.Security;

public sealed record AuthenticatedClaims(string SubjectId, string? Email, string? FullName);

public static class Auth0ClaimsHelper
{
    public static AuthenticatedClaims? GetClaims(ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated != true)
            return null;

        var sub = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                  ?? user.FindFirst("sub")?.Value;

        if (string.IsNullOrWhiteSpace(sub))
            return null;

        var email = user.FindFirst(ClaimTypes.Email)?.Value
                    ?? user.FindFirst("email")?.Value;

        var name = user.FindFirst("name")?.Value
                   ?? user.FindFirst(ClaimTypes.Name)?.Value
                   ?? email;

        return new AuthenticatedClaims(sub, email, name);
    }
}

public static class EnterpriseAuthorizationExtensions
{
    /// <summary>
    /// Enforces Auth0 authentication and enterprise-scoped RBAC permission when Auth:Enabled is true.
    /// When Auth:Enabled is false, requests pass through for local/initial sandbox testing.
    /// </summary>
    public static RouteHandlerBuilder RequireEnterprisePermission(
        this RouteHandlerBuilder builder,
        EnterprisePermission requiredPermission)
    {
        return builder.AddEndpointFilter(async (context, next) =>
        {
            var httpContext = context.HttpContext;
            var config = httpContext.RequestServices.GetRequiredService<IConfiguration>();

            if (!config.GetValue("Auth:Enabled", false))
                return await next(context);

            var claims = Auth0ClaimsHelper.GetClaims(httpContext.User);
            if (claims is null)
                return Results.Unauthorized();

            var slug = httpContext.Request.RouteValues["slug"]?.ToString();
            if (string.IsNullOrWhiteSpace(slug))
                return Results.BadRequest(new { error = "Enterprise slug is missing from route." });

            var identityService = httpContext.RequestServices.GetRequiredService<IdentityAndMembershipService>();
            var allowed = await identityService.HasEnterprisePermissionAsync(
                claims.SubjectId, slug, requiredPermission, httpContext.RequestAborted);

            return allowed
                ? await next(context)
                : Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Forbidden",
                    detail: $"Missing required enterprise permission: {requiredPermission}.");
        });
    }
}
