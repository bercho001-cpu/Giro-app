using Giro.Domain.Common;
using Giro.Domain.Enums;

namespace Giro.Domain.Entities;

/// <summary>
/// Invitation allowing an employee or co-owner to join an enterprise with an assigned rank.
/// Stores only a SHA-256 hash of the one-time invitation token.
/// </summary>
public sealed class EnterpriseInvitation : Entity
{
    private EnterpriseInvitation() { }

    public EnterpriseInvitation(
        Guid enterpriseId,
        string email,
        EnterpriseRole role,
        string tokenHash,
        Guid invitedByUserId,
        DateTimeOffset expiresAtUtc,
        decimal? ownershipPercentage = null)
    {
        if (string.IsNullOrWhiteSpace(email))
            throw new ArgumentException("Invitation email is required.", nameof(email));
        if (string.IsNullOrWhiteSpace(tokenHash))
            throw new ArgumentException("Token hash is required.", nameof(tokenHash));
        if (role == EnterpriseRole.PrimaryOwner)
            throw new InvalidOperationException("Cannot invite a user as PrimaryOwner.");
        if (ownershipPercentage.HasValue && (ownershipPercentage.Value < 0m || ownershipPercentage.Value > 100m))
            throw new ArgumentOutOfRangeException(nameof(ownershipPercentage), "Ownership percentage must be between 0 and 100.");

        EnterpriseId = enterpriseId;
        Email = email.Trim().ToLowerInvariant();
        Role = role;
        OwnershipPercentage = ownershipPercentage;
        TokenHash = tokenHash.Trim().ToLowerInvariant();
        InvitedByUserId = invitedByUserId;
        ExpiresAtUtc = expiresAtUtc.ToUniversalTime();
    }

    public Guid EnterpriseId { get; private set; }
    public string Email { get; private set; } = string.Empty;
    public EnterpriseRole Role { get; private set; }
    public decimal? OwnershipPercentage { get; private set; }
    public string TokenHash { get; private set; } = string.Empty;
    public Guid InvitedByUserId { get; private set; }
    public DateTimeOffset ExpiresAtUtc { get; private set; }
    public DateTimeOffset? AcceptedAtUtc { get; private set; }
    public Guid? AcceptedByUserId { get; private set; }

    public bool IsPending(DateTimeOffset nowUtc) =>
        AcceptedAtUtc is null && ExpiresAtUtc > nowUtc;

    public void Accept(Guid userId, DateTimeOffset nowUtc)
    {
        if (AcceptedAtUtc.HasValue)
            throw new InvalidOperationException("Invitation has already been accepted.");
        if (ExpiresAtUtc <= nowUtc)
            throw new InvalidOperationException("Invitation has expired.");

        AcceptedByUserId = userId;
        AcceptedAtUtc = nowUtc.ToUniversalTime();
        Touch();
    }
}
