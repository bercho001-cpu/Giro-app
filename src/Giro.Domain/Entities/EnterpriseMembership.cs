using Giro.Domain.Common;
using Giro.Domain.Enums;

namespace Giro.Domain.Entities;

/// <summary>
/// Many-to-many membership connecting an AppUser to an Enterprise with an ownership/employee rank
/// and fine-grained permission overrides.
/// </summary>
public sealed class EnterpriseMembership : Entity
{
    private EnterpriseMembership() { }

    public EnterpriseMembership(
        Guid enterpriseId,
        Guid userId,
        EnterpriseRole role,
        decimal? ownershipPercentage = null,
        EnterprisePermission additionalPermissions = EnterprisePermission.None,
        EnterprisePermission revokedPermissions = EnterprisePermission.None)
    {
        ValidateOwnershipPercentage(ownershipPercentage);

        EnterpriseId = enterpriseId;
        UserId = userId;
        Role = role;
        OwnershipPercentage = ownershipPercentage;
        AdditionalPermissions = additionalPermissions;
        RevokedPermissions = revokedPermissions;
        Status = MembershipStatus.Active;
    }

    public Guid EnterpriseId { get; private set; }
    public Guid UserId { get; private set; }
    public EnterpriseRole Role { get; private set; }
    public decimal? OwnershipPercentage { get; private set; }
    public MembershipStatus Status { get; private set; }
    public EnterprisePermission AdditionalPermissions { get; private set; }
    public EnterprisePermission RevokedPermissions { get; private set; }

    public EnterprisePermission GetEffectivePermissions() =>
        (GetDefaultPermissions(Role) | AdditionalPermissions) & ~RevokedPermissions;

    public bool HasPermission(EnterprisePermission permission) =>
        Status == MembershipStatus.Active && (GetEffectivePermissions() & permission) == permission;

    public void UpdateRoleAndPermissions(
        EnterpriseRole role,
        decimal? ownershipPercentage,
        EnterprisePermission additionalPermissions,
        EnterprisePermission revokedPermissions)
    {
        if (Role == EnterpriseRole.PrimaryOwner && role != EnterpriseRole.PrimaryOwner)
            throw new InvalidOperationException("Cannot demote the PrimaryOwner directly.");

        ValidateOwnershipPercentage(ownershipPercentage);

        Role = role;
        OwnershipPercentage = ownershipPercentage;
        AdditionalPermissions = additionalPermissions;
        RevokedPermissions = revokedPermissions;
        Touch();
    }

    public void Suspend()
    {
        if (Role == EnterpriseRole.PrimaryOwner)
            throw new InvalidOperationException("Cannot suspend the PrimaryOwner of an enterprise.");

        Status = MembershipStatus.Suspended;
        Touch();
    }

    public void Activate()
    {
        Status = MembershipStatus.Active;
        Touch();
    }

    public static EnterprisePermission GetDefaultPermissions(EnterpriseRole role) => role switch
    {
        EnterpriseRole.PrimaryOwner => EnterprisePermission.All,
        EnterpriseRole.CoOwner => EnterprisePermission.All,
        EnterpriseRole.Admin => EnterprisePermission.OrdersRead
                                | EnterprisePermission.CatalogWrite
                                | EnterprisePermission.SlotsWrite
                                | EnterprisePermission.AgentWrite
                                | EnterprisePermission.PaymentsWrite
                                | EnterprisePermission.MembersManage
                                | EnterprisePermission.VerificationSubmit,
        EnterpriseRole.Manager => EnterprisePermission.OrdersRead
                                  | EnterprisePermission.CatalogWrite
                                  | EnterprisePermission.SlotsWrite
                                  | EnterprisePermission.AgentWrite,
        EnterpriseRole.Staff => EnterprisePermission.OrdersRead
                                | EnterprisePermission.CatalogWrite
                                | EnterprisePermission.SlotsWrite,
        EnterpriseRole.Viewer => EnterprisePermission.OrdersRead,
        _ => EnterprisePermission.None
    };

    private static void ValidateOwnershipPercentage(decimal? percentage)
    {
        if (percentage.HasValue && (percentage.Value < 0m || percentage.Value > 100m))
            throw new ArgumentOutOfRangeException(nameof(percentage), "Ownership percentage must be between 0 and 100.");
    }
}
