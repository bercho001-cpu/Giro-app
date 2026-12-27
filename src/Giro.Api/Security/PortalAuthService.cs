using Giro.Application.Features.Identity;
using Giro.Domain.Enums;
using Microsoft.AspNetCore.Components.Authorization;

namespace Giro.Api.Security;

public sealed class PortalSessionInfo
{
    public bool AuthEnabled { get; init; }
    public bool OidcConfigured { get; init; }
    public bool IsAuthenticated { get; init; }
    public string? SubjectId { get; init; }
    public string? Email { get; init; }
    public string? FullName { get; init; }
    public bool IsPlatformAdmin { get; init; }
}

/// <summary>
/// Resolves the current Blazor Server portal user and enterprise RBAC permissions
/// safely whether Auth0 is enabled, OIDC-configured, or disabled for local dev.
/// </summary>
public sealed class PortalAuthService(
    IConfiguration configuration,
    IServiceProvider serviceProvider,
    IdentityAndMembershipService identityService)
{
    public bool IsAuthEnabled => configuration.GetValue("Auth:Enabled", false);

    public bool IsOidcConfigured =>
        IsAuthEnabled
        && !string.IsNullOrWhiteSpace(configuration["Auth0:Domain"])
        && !string.IsNullOrWhiteSpace(configuration["Auth0:ClientId"])
        && !string.IsNullOrWhiteSpace(configuration["Auth0:ClientSecret"]);

    public async Task<PortalSessionInfo> GetSessionAsync(CancellationToken ct = default)
    {
        if (!IsAuthEnabled)
        {
            return new PortalSessionInfo
            {
                AuthEnabled = false,
                OidcConfigured = false,
                IsAuthenticated = false
            };
        }

        var authStateProvider = serviceProvider.GetService<AuthenticationStateProvider>();
        if (authStateProvider is null)
        {
            return new PortalSessionInfo
            {
                AuthEnabled = true,
                OidcConfigured = IsOidcConfigured,
                IsAuthenticated = false
            };
        }

        var state = await authStateProvider.GetAuthenticationStateAsync();
        var claims = Auth0ClaimsHelper.GetClaims(state.User);
        if (claims is null)
        {
            return new PortalSessionInfo
            {
                AuthEnabled = true,
                OidcConfigured = IsOidcConfigured,
                IsAuthenticated = false
            };
        }

        var profile = await identityService.EnsureCurrentUserAsync(
            claims.SubjectId, claims.Email, claims.FullName, ct);

        return new PortalSessionInfo
        {
            AuthEnabled = true,
            OidcConfigured = IsOidcConfigured,
            IsAuthenticated = true,
            SubjectId = claims.SubjectId,
            Email = profile.IsSuccess ? profile.Value!.Email : claims.Email,
            FullName = profile.IsSuccess ? profile.Value!.FullName : claims.FullName,
            IsPlatformAdmin = profile.IsSuccess && profile.Value!.IsPlatformAdmin
        };
    }

    public async Task<bool> CanAccessAsync(
        PortalSessionInfo session,
        string enterpriseSlug,
        EnterprisePermission permission,
        CancellationToken ct = default)
    {
        if (!session.AuthEnabled)
            return true;
        if (!session.IsAuthenticated || string.IsNullOrWhiteSpace(session.SubjectId))
            return false;
        if (session.IsPlatformAdmin)
            return true;

        return await identityService.HasEnterprisePermissionAsync(
            session.SubjectId, enterpriseSlug, permission, ct);
    }
}
