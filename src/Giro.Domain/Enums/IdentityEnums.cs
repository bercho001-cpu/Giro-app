namespace Giro.Domain.Enums;

/// <summary>
/// Hierarchical ownership and employee rank within an enterprise.
/// Numeric values represent authority order.
/// </summary>
public enum EnterpriseRole
{
    Viewer = 1,
    Staff = 2,
    Manager = 3,
    Admin = 4,
    CoOwner = 5,
    PrimaryOwner = 6
}

public enum MembershipStatus
{
    Active = 1,
    Invited = 2,
    Suspended = 3
}

public enum VerificationStatus
{
    Pending = 1,
    Approved = 2,
    Rejected = 3
}

[Flags]
public enum EnterprisePermission
{
    None = 0,
    OrdersRead = 1 << 0,
    CatalogWrite = 1 << 1,
    SlotsWrite = 1 << 2,
    AgentWrite = 1 << 3,
    PaymentsWrite = 1 << 4,
    MembersManage = 1 << 5,
    VerificationSubmit = 1 << 6,
    EnterpriseManage = 1 << 7,
    All = OrdersRead | CatalogWrite | SlotsWrite | AgentWrite | PaymentsWrite | MembersManage | VerificationSubmit | EnterpriseManage
}
