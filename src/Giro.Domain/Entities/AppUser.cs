using Giro.Domain.Common;

namespace Giro.Domain.Entities;

/// <summary>
/// Platform user linked to an external identity provider subject (e.g., Auth0 / Google OAuth via Auth0).
/// One user can own or work across multiple enterprises via EnterpriseMembership.
/// </summary>
public sealed class AppUser : Entity
{
    private AppUser() { }

    public AppUser(string externalSubjectId, string email, string fullName, bool isPlatformAdmin = false)
    {
        if (string.IsNullOrWhiteSpace(externalSubjectId))
            throw new ArgumentException("External subject ID is required.", nameof(externalSubjectId));
        if (string.IsNullOrWhiteSpace(email))
            throw new ArgumentException("Email is required.", nameof(email));

        ExternalSubjectId = externalSubjectId.Trim();
        Email = email.Trim().ToLowerInvariant();
        FullName = string.IsNullOrWhiteSpace(fullName) ? Email : fullName.Trim();
        IsActive = true;
        IsPlatformAdmin = isPlatformAdmin;
    }

    public string ExternalSubjectId { get; private set; } = string.Empty;
    public string Email { get; private set; } = string.Empty;
    public string FullName { get; private set; } = string.Empty;
    public bool IsActive { get; private set; }
    public bool IsPlatformAdmin { get; private set; }

    public void UpdateProfile(string? email, string? fullName)
    {
        if (!string.IsNullOrWhiteSpace(email))
            Email = email.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(fullName))
            FullName = fullName.Trim();
        Touch();
    }

    public void Deactivate()
    {
        IsActive = false;
        Touch();
    }

    public void Activate()
    {
        IsActive = true;
        Touch();
    }

    public void GrantPlatformAdmin()
    {
        IsPlatformAdmin = true;
        Touch();
    }

    public void RevokePlatformAdmin()
    {
        IsPlatformAdmin = false;
        Touch();
    }
}
