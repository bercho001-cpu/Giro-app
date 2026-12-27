using System.Security.Cryptography;
using System.Text;
using Giro.Application.Common.Interfaces;
using Giro.Application.Common.Models;
using Giro.Application.Features.Enterprises;
using Giro.Domain.Entities;
using Giro.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Giro.Application.Features.Identity;

public sealed record UserProfileDto(
    Guid Id,
    string ExternalSubjectId,
    string Email,
    string FullName,
    bool IsActive,
    bool IsPlatformAdmin);

public sealed record MyEnterpriseMembershipDto(
    Guid EnterpriseId,
    string EnterpriseName,
    string EnterpriseSlug,
    EnterpriseRole Role,
    decimal? OwnershipPercentage,
    MembershipStatus Status,
    IReadOnlyList<string> EffectivePermissions,
    bool IsVerifiedForProduction);

public sealed record EnterpriseMemberDto(
    Guid MembershipId,
    Guid UserId,
    string Email,
    string FullName,
    EnterpriseRole Role,
    decimal? OwnershipPercentage,
    MembershipStatus Status,
    EnterprisePermission AdditionalPermissions,
    EnterprisePermission RevokedPermissions,
    IReadOnlyList<string> EffectivePermissions);

public sealed record InviteMemberRequest(
    string Email,
    EnterpriseRole Role,
    decimal? OwnershipPercentage = null,
    int ExpiresInHours = 72);

public sealed record InvitationCreatedDto(
    Guid InvitationId,
    string Email,
    EnterpriseRole Role,
    decimal? OwnershipPercentage,
    DateTimeOffset ExpiresAtUtc,
    string OneTimeToken);

public sealed record AcceptInvitationRequest(string Token);

public sealed record UpdateMemberRoleRequest(
    EnterpriseRole Role,
    decimal? OwnershipPercentage = null,
    EnterprisePermission AdditionalPermissions = EnterprisePermission.None,
    EnterprisePermission RevokedPermissions = EnterprisePermission.None);

public sealed record SubmitVerificationRequest(
    string DocumentType,
    string DocumentNumberMasked,
    string DocumentFileUrl);

public sealed record EnterpriseVerificationDto(
    Guid Id,
    Guid EnterpriseId,
    string DocumentType,
    string DocumentNumberMasked,
    string DocumentFileUrl,
    VerificationStatus Status,
    Guid? ReviewedByUserId,
    DateTimeOffset? ReviewedAtUtc,
    string? RejectionReason,
    DateTimeOffset CreatedAtUtc);

public sealed record ReviewVerificationRequest(
    bool Approve,
    string? RejectionReason = null);

public sealed class IdentityAndMembershipService(IGiroDbContext db, EnterpriseService enterpriseService)
{
    public async Task<Result<UserProfileDto>> EnsureCurrentUserAsync(
        string externalSubjectId,
        string? email,
        string? fullName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(externalSubjectId))
            return Result<UserProfileDto>.Failure("Authenticated subject claim is missing.");

        var normalizedSub = externalSubjectId.Trim();
        var user = await db.AppUsers.FirstOrDefaultAsync(u => u.ExternalSubjectId == normalizedSub, ct);

        if (user is null)
        {
            var resolvedEmail = string.IsNullOrWhiteSpace(email)
                ? $"{HashToken(normalizedSub)[..12]}@unknown.local"
                : email.Trim().ToLowerInvariant();
            var resolvedName = string.IsNullOrWhiteSpace(fullName) ? resolvedEmail : fullName.Trim();

            user = new AppUser(normalizedSub, resolvedEmail, resolvedName);
            db.AppUsers.Add(user);
            await db.SaveChangesAsync(ct);
        }
        else if ((!string.IsNullOrWhiteSpace(email) && !string.Equals(user.Email, email.Trim(), StringComparison.OrdinalIgnoreCase))
                 || (!string.IsNullOrWhiteSpace(fullName) && !string.Equals(user.FullName, fullName.Trim(), StringComparison.Ordinal)))
        {
            user.UpdateProfile(email, fullName);
            await db.SaveChangesAsync(ct);
        }

        if (!user.IsActive)
            return Result<UserProfileDto>.Failure("User account is deactivated.");

        return Result<UserProfileDto>.Success(MapUser(user));
    }

    public async Task<Result<EnterpriseSummaryDto>> CreateEnterpriseWithOwnerAsync(
        string externalSubjectId,
        string? email,
        string? fullName,
        CreateEnterpriseRequest request,
        CancellationToken ct)
    {
        var userResult = await EnsureCurrentUserAsync(externalSubjectId, email, fullName, ct);
        if (userResult.IsFailure)
            return Result<EnterpriseSummaryDto>.Failure(userResult.Error!);

        var created = await enterpriseService.CreateAsync(request, ct);
        if (created.IsFailure)
            return created;

        var membership = new EnterpriseMembership(
            created.Value!.Id,
            userResult.Value!.Id,
            EnterpriseRole.PrimaryOwner,
            ownershipPercentage: 100m);

        db.EnterpriseMemberships.Add(membership);
        await db.SaveChangesAsync(ct);

        return created;
    }

    public async Task<Result<IReadOnlyList<MyEnterpriseMembershipDto>>> ListMyEnterprisesAsync(
        string externalSubjectId,
        CancellationToken ct)
    {
        var user = await db.AppUsers.AsNoTracking()
            .FirstOrDefaultAsync(u => u.ExternalSubjectId == externalSubjectId.Trim(), ct);

        if (user is null)
            return Result<IReadOnlyList<MyEnterpriseMembershipDto>>.Success([]);

        var memberships = await db.EnterpriseMemberships
            .AsNoTracking()
            .Where(m => m.UserId == user.Id)
            .ToListAsync(ct);

        if (memberships.Count == 0)
            return Result<IReadOnlyList<MyEnterpriseMembershipDto>>.Success([]);

        var enterpriseIds = memberships.Select(m => m.EnterpriseId).Distinct().ToList();
        var enterprises = await db.Enterprises
            .AsNoTracking()
            .Where(e => enterpriseIds.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, ct);

        var verifiedIds = await db.EnterpriseVerifications
            .AsNoTracking()
            .Where(v => enterpriseIds.Contains(v.EnterpriseId) && v.Status == VerificationStatus.Approved)
            .Select(v => v.EnterpriseId)
            .Distinct()
            .ToListAsync(ct);

        var verifiedSet = verifiedIds.ToHashSet();

        var results = memberships
            .Where(m => enterprises.ContainsKey(m.EnterpriseId))
            .Select(m =>
            {
                var ent = enterprises[m.EnterpriseId];
                return new MyEnterpriseMembershipDto(
                    ent.Id,
                    ent.Name,
                    ent.Slug,
                    m.Role,
                    m.OwnershipPercentage,
                    m.Status,
                    FormatPermissions(m.GetEffectivePermissions()),
                    verifiedSet.Contains(ent.Id));
            })
            .OrderBy(r => r.EnterpriseName)
            .ToList();

        return Result<IReadOnlyList<MyEnterpriseMembershipDto>>.Success(results);
    }

    public async Task<bool> HasEnterprisePermissionAsync(
        string externalSubjectId,
        string enterpriseSlug,
        EnterprisePermission requiredPermission,
        CancellationToken ct)
    {
        var normalizedSlug = enterpriseSlug.Trim().ToLowerInvariant();
        var user = await db.AppUsers.AsNoTracking()
            .FirstOrDefaultAsync(u => u.ExternalSubjectId == externalSubjectId.Trim() && u.IsActive, ct);

        if (user is null)
            return false;

        if (user.IsPlatformAdmin)
            return true;

        var enterprise = await db.Enterprises.AsNoTracking()
            .FirstOrDefaultAsync(e => e.Slug == normalizedSlug, ct);

        if (enterprise is null)
            return false;

        var membership = await db.EnterpriseMemberships.AsNoTracking()
            .FirstOrDefaultAsync(m => m.EnterpriseId == enterprise.Id && m.UserId == user.Id, ct);

        return membership is not null && membership.HasPermission(requiredPermission);
    }

    public async Task<Result<IReadOnlyList<EnterpriseMemberDto>>> ListMembersAsync(
        string enterpriseSlug,
        CancellationToken ct)
    {
        var enterprise = await FindEnterpriseAsync(enterpriseSlug, ct);
        if (enterprise is null)
            return Result<IReadOnlyList<EnterpriseMemberDto>>.Failure($"Enterprise '{enterpriseSlug}' not found.");

        var memberships = await db.EnterpriseMemberships
            .AsNoTracking()
            .Where(m => m.EnterpriseId == enterprise.Id)
            .ToListAsync(ct);

        var userIds = memberships.Select(m => m.UserId).Distinct().ToList();
        var users = await db.AppUsers.AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, ct);

        var dtos = memberships
            .Where(m => users.ContainsKey(m.UserId))
            .OrderByDescending(m => m.Role)
            .ThenBy(m => users[m.UserId].Email)
            .Select(m =>
            {
                var u = users[m.UserId];
                return new EnterpriseMemberDto(
                    m.Id,
                    u.Id,
                    u.Email,
                    u.FullName,
                    m.Role,
                    m.OwnershipPercentage,
                    m.Status,
                    m.AdditionalPermissions,
                    m.RevokedPermissions,
                    FormatPermissions(m.GetEffectivePermissions()));
            })
            .ToList();

        return Result<IReadOnlyList<EnterpriseMemberDto>>.Success(dtos);
    }

    public async Task<Result<InvitationCreatedDto>> InviteMemberAsync(
        string actorSubjectId,
        string enterpriseSlug,
        InviteMemberRequest request,
        CancellationToken ct)
    {
        if (request.Role == EnterpriseRole.PrimaryOwner)
            return Result<InvitationCreatedDto>.Failure("Cannot invite a user as PrimaryOwner.");

        var enterprise = await FindEnterpriseAsync(enterpriseSlug, ct);
        if (enterprise is null)
            return Result<InvitationCreatedDto>.Failure($"Enterprise '{enterpriseSlug}' not found.");

        var actorCheck = await GetActorWithMembershipAsync(actorSubjectId, enterprise.Id, EnterprisePermission.MembersManage, ct);
        if (actorCheck.IsFailure)
            return Result<InvitationCreatedDto>.Failure(actorCheck.Error!);

        var (actor, actorMembership) = actorCheck.Value;
        if (!actor.IsPlatformAdmin && !CanAssignRole(actorMembership!.Role, request.Role))
            return Result<InvitationCreatedDto>.Failure($"Your role '{actorMembership.Role}' cannot invite role '{request.Role}'.");

        var rawToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var tokenHash = HashToken(rawToken);
        var expiresAt = DateTimeOffset.UtcNow.AddHours(Math.Clamp(request.ExpiresInHours, 1, 720));

        var invitation = new EnterpriseInvitation(
            enterprise.Id,
            request.Email,
            request.Role,
            tokenHash,
            actor.Id,
            expiresAt,
            request.OwnershipPercentage);

        db.EnterpriseInvitations.Add(invitation);
        await db.SaveChangesAsync(ct);

        return Result<InvitationCreatedDto>.Success(new InvitationCreatedDto(
            invitation.Id,
            invitation.Email,
            invitation.Role,
            invitation.OwnershipPercentage,
            invitation.ExpiresAtUtc,
            rawToken));
    }

    public async Task<Result<MyEnterpriseMembershipDto>> AcceptInvitationAsync(
        string userSubjectId,
        string? userEmail,
        string? userFullName,
        string rawToken,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            return Result<MyEnterpriseMembershipDto>.Failure("Invitation token is required.");

        var userResult = await EnsureCurrentUserAsync(userSubjectId, userEmail, userFullName, ct);
        if (userResult.IsFailure)
            return Result<MyEnterpriseMembershipDto>.Failure(userResult.Error!);

        var user = userResult.Value!;
        var tokenHash = HashToken(rawToken.Trim());
        var invitation = await db.EnterpriseInvitations
            .FirstOrDefaultAsync(i => i.TokenHash == tokenHash, ct);

        if (invitation is null)
            return Result<MyEnterpriseMembershipDto>.Failure("Invalid invitation token.");

        var now = DateTimeOffset.UtcNow;
        if (!invitation.IsPending(now))
            return Result<MyEnterpriseMembershipDto>.Failure("Invitation has already been accepted or has expired.");

        if (!string.Equals(invitation.Email, user.Email, StringComparison.OrdinalIgnoreCase))
            return Result<MyEnterpriseMembershipDto>.Failure("This invitation was issued to a different email address.");

        var enterprise = await db.Enterprises.FirstOrDefaultAsync(e => e.Id == invitation.EnterpriseId, ct);
        if (enterprise is null)
            return Result<MyEnterpriseMembershipDto>.Failure("Target enterprise no longer exists.");

        invitation.Accept(user.Id, now);

        var membership = await db.EnterpriseMemberships
            .FirstOrDefaultAsync(m => m.EnterpriseId == invitation.EnterpriseId && m.UserId == user.Id, ct);

        if (membership is null)
        {
            membership = new EnterpriseMembership(
                invitation.EnterpriseId,
                user.Id,
                invitation.Role,
                invitation.OwnershipPercentage);
            db.EnterpriseMemberships.Add(membership);
        }
        else
        {
            membership.UpdateRoleAndPermissions(
                invitation.Role,
                invitation.OwnershipPercentage,
                membership.AdditionalPermissions,
                membership.RevokedPermissions);
            membership.Activate();
        }

        await db.SaveChangesAsync(ct);

        var isVerified = await IsEnterpriseVerifiedAsync(enterprise.Id, ct);
        return Result<MyEnterpriseMembershipDto>.Success(new MyEnterpriseMembershipDto(
            enterprise.Id,
            enterprise.Name,
            enterprise.Slug,
            membership.Role,
            membership.OwnershipPercentage,
            membership.Status,
            FormatPermissions(membership.GetEffectivePermissions()),
            isVerified));
    }

    public async Task<Result<EnterpriseMemberDto>> UpdateMemberRoleAsync(
        string actorSubjectId,
        string enterpriseSlug,
        Guid membershipId,
        UpdateMemberRoleRequest request,
        CancellationToken ct)
    {
        var enterprise = await FindEnterpriseAsync(enterpriseSlug, ct);
        if (enterprise is null)
            return Result<EnterpriseMemberDto>.Failure($"Enterprise '{enterpriseSlug}' not found.");

        var actorCheck = await GetActorWithMembershipAsync(actorSubjectId, enterprise.Id, EnterprisePermission.MembersManage, ct);
        if (actorCheck.IsFailure)
            return Result<EnterpriseMemberDto>.Failure(actorCheck.Error!);

        var (actor, actorMembership) = actorCheck.Value;
        var target = await db.EnterpriseMemberships
            .FirstOrDefaultAsync(m => m.Id == membershipId && m.EnterpriseId == enterprise.Id, ct);

        if (target is null)
            return Result<EnterpriseMemberDto>.Failure("Membership not found.");

        if (!actor.IsPlatformAdmin)
        {
            if (target.Role == EnterpriseRole.PrimaryOwner && actorMembership!.Role != EnterpriseRole.PrimaryOwner)
                return Result<EnterpriseMemberDto>.Failure("Only the PrimaryOwner can modify PrimaryOwner permissions.");
            if (!CanAssignRole(actorMembership!.Role, request.Role))
                return Result<EnterpriseMemberDto>.Failure($"Your role '{actorMembership.Role}' cannot assign role '{request.Role}'.");
            if (target.Role >= actorMembership.Role && actorMembership.Role != EnterpriseRole.PrimaryOwner)
                return Result<EnterpriseMemberDto>.Failure("Cannot modify a member of equal or higher rank.");
        }

        target.UpdateRoleAndPermissions(
            request.Role,
            request.OwnershipPercentage,
            request.AdditionalPermissions,
            request.RevokedPermissions);

        await db.SaveChangesAsync(ct);

        var targetUser = await db.AppUsers.AsNoTracking().FirstAsync(u => u.Id == target.UserId, ct);
        return Result<EnterpriseMemberDto>.Success(new EnterpriseMemberDto(
            target.Id,
            targetUser.Id,
            targetUser.Email,
            targetUser.FullName,
            target.Role,
            target.OwnershipPercentage,
            target.Status,
            target.AdditionalPermissions,
            target.RevokedPermissions,
            FormatPermissions(target.GetEffectivePermissions())));
    }

    public async Task<Result> SuspendMemberAsync(
        string actorSubjectId,
        string enterpriseSlug,
        Guid membershipId,
        CancellationToken ct)
    {
        var enterprise = await FindEnterpriseAsync(enterpriseSlug, ct);
        if (enterprise is null)
            return Result.Failure($"Enterprise '{enterpriseSlug}' not found.");

        var actorCheck = await GetActorWithMembershipAsync(actorSubjectId, enterprise.Id, EnterprisePermission.MembersManage, ct);
        if (actorCheck.IsFailure)
            return Result.Failure(actorCheck.Error!);

        var (actor, actorMembership) = actorCheck.Value;
        var target = await db.EnterpriseMemberships
            .FirstOrDefaultAsync(m => m.Id == membershipId && m.EnterpriseId == enterprise.Id, ct);

        if (target is null)
            return Result.Failure("Membership not found.");

        if (!actor.IsPlatformAdmin && target.Role >= actorMembership!.Role && actorMembership.Role != EnterpriseRole.PrimaryOwner)
            return Result.Failure("Cannot suspend a member of equal or higher rank.");

        target.Suspend();
        await db.SaveChangesAsync(ct);
        return Result.Success();
    }

    public async Task<Result<EnterpriseVerificationDto>> SubmitVerificationAsync(
        string actorSubjectId,
        string enterpriseSlug,
        SubmitVerificationRequest request,
        CancellationToken ct)
    {
        var enterprise = await FindEnterpriseAsync(enterpriseSlug, ct);
        if (enterprise is null)
            return Result<EnterpriseVerificationDto>.Failure($"Enterprise '{enterpriseSlug}' not found.");

        var actorCheck = await GetActorWithMembershipAsync(actorSubjectId, enterprise.Id, EnterprisePermission.VerificationSubmit, ct);
        if (actorCheck.IsFailure)
            return Result<EnterpriseVerificationDto>.Failure(actorCheck.Error!);

        var verification = new EnterpriseVerification(
            enterprise.Id,
            actorCheck.Value.Actor.Id,
            request.DocumentType,
            request.DocumentNumberMasked,
            request.DocumentFileUrl);

        db.EnterpriseVerifications.Add(verification);
        await db.SaveChangesAsync(ct);

        return Result<EnterpriseVerificationDto>.Success(MapVerification(verification));
    }

    public async Task<Result<IReadOnlyList<EnterpriseVerificationDto>>> ListVerificationsAsync(
        string enterpriseSlug,
        CancellationToken ct)
    {
        var enterprise = await FindEnterpriseAsync(enterpriseSlug, ct);
        if (enterprise is null)
            return Result<IReadOnlyList<EnterpriseVerificationDto>>.Failure($"Enterprise '{enterpriseSlug}' not found.");

        var items = await db.EnterpriseVerifications
            .AsNoTracking()
            .Where(v => v.EnterpriseId == enterprise.Id)
            .OrderByDescending(v => v.CreatedAtUtc)
            .ToListAsync(ct);

        return Result<IReadOnlyList<EnterpriseVerificationDto>>.Success(items.Select(MapVerification).ToList());
    }

    public async Task<Result<EnterpriseVerificationDto>> ReviewVerificationAsync(
        string reviewerSubjectId,
        Guid verificationId,
        ReviewVerificationRequest request,
        CancellationToken ct)
    {
        var reviewer = await db.AppUsers
            .FirstOrDefaultAsync(u => u.ExternalSubjectId == reviewerSubjectId.Trim() && u.IsActive, ct);

        if (reviewer is null || !reviewer.IsPlatformAdmin)
            return Result<EnterpriseVerificationDto>.Failure("Only a platform administrator can review enterprise documents.");

        var verification = await db.EnterpriseVerifications
            .FirstOrDefaultAsync(v => v.Id == verificationId, ct);

        if (verification is null)
            return Result<EnterpriseVerificationDto>.Failure("Verification submission not found.");

        if (request.Approve)
            verification.Approve(reviewer.Id);
        else
            verification.Reject(reviewer.Id, request.RejectionReason ?? string.Empty);

        await db.SaveChangesAsync(ct);
        return Result<EnterpriseVerificationDto>.Success(MapVerification(verification));
    }

    public Task<bool> IsEnterpriseVerifiedAsync(Guid enterpriseId, CancellationToken ct) =>
        db.EnterpriseVerifications
            .AsNoTracking()
            .AnyAsync(v => v.EnterpriseId == enterpriseId && v.Status == VerificationStatus.Approved, ct);

    public async Task<bool> IsEnterpriseSlugVerifiedAsync(string enterpriseSlug, CancellationToken ct)
    {
        var enterprise = await FindEnterpriseAsync(enterpriseSlug, ct);
        return enterprise is not null && await IsEnterpriseVerifiedAsync(enterprise.Id, ct);
    }

    public static string HashToken(string rawToken) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));

    private static bool CanAssignRole(EnterpriseRole actorRole, EnterpriseRole targetRole) =>
        actorRole == EnterpriseRole.PrimaryOwner
            ? targetRole <= EnterpriseRole.PrimaryOwner
            : targetRole < actorRole;

    private async Task<Result<(AppUser Actor, EnterpriseMembership? Membership)>> GetActorWithMembershipAsync(
        string actorSubjectId,
        Guid enterpriseId,
        EnterprisePermission requiredPermission,
        CancellationToken ct)
    {
        var actor = await db.AppUsers
            .FirstOrDefaultAsync(u => u.ExternalSubjectId == actorSubjectId.Trim() && u.IsActive, ct);

        if (actor is null)
            return Result<(AppUser, EnterpriseMembership?)>.Failure("User account not found or inactive.");

        if (actor.IsPlatformAdmin)
            return Result<(AppUser, EnterpriseMembership?)>.Success((actor, null));

        var membership = await db.EnterpriseMemberships
            .FirstOrDefaultAsync(m => m.EnterpriseId == enterpriseId && m.UserId == actor.Id, ct);

        if (membership is null || !membership.HasPermission(requiredPermission))
            return Result<(AppUser, EnterpriseMembership?)>.Failure($"Missing required permission: {requiredPermission}.");

        return Result<(AppUser, EnterpriseMembership?)>.Success((actor, membership));
    }

    private Task<Enterprise?> FindEnterpriseAsync(string slug, CancellationToken ct)
    {
        var normalized = slug.Trim().ToLowerInvariant();
        return db.Enterprises.AsNoTracking().FirstOrDefaultAsync(e => e.Slug == normalized, ct);
    }

    private static UserProfileDto MapUser(AppUser u) =>
        new(u.Id, u.ExternalSubjectId, u.Email, u.FullName, u.IsActive, u.IsPlatformAdmin);

    private static EnterpriseVerificationDto MapVerification(EnterpriseVerification v) =>
        new(v.Id, v.EnterpriseId, v.DocumentType, v.DocumentNumberMasked, v.DocumentFileUrl,
            v.Status, v.ReviewedByUserId, v.ReviewedAtUtc, v.RejectionReason, v.CreatedAtUtc);

    private static IReadOnlyList<string> FormatPermissions(EnterprisePermission perms)
    {
        var list = new List<string>();
        foreach (var flag in Enum.GetValues<EnterprisePermission>())
        {
            if (flag is EnterprisePermission.None or EnterprisePermission.All)
                continue;
            if ((perms & flag) == flag)
                list.Add(flag.ToString());
        }
        return list;
    }
}
