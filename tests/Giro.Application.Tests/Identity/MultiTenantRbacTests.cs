using Giro.Application.Features.Enterprises;
using Giro.Application.Features.Identity;
using Giro.Application.Tests.TestSupport;
using Giro.Domain.Entities;
using Giro.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Giro.Application.Tests.Identity;

/// <summary>
/// Domain and Application tests for multi-tenant Auth0 identity, many-to-many
/// user-enterprise memberships, ownership/employee ranks, permission overrides,
/// invitations, and production document verification.
/// </summary>
public sealed class MultiTenantRbacTests
{
    // ── Domain Invariants ──────────────────────────────────────────────────

    [Fact]
    public void AppUser_NormalizesFieldsAndGuardsRequiredInputs()
    {
        Assert.Throws<ArgumentException>(() => new AppUser(" ", "a@b.com", "Name"));
        Assert.Throws<ArgumentException>(() => new AppUser("auth0|1", " ", "Name"));

        var user = new AppUser("  auth0|abc  ", "  Owner@Example.COM ", "  Ana Silva ");
        Assert.Equal("auth0|abc", user.ExternalSubjectId);
        Assert.Equal("owner@example.com", user.Email);
        Assert.Equal("Ana Silva", user.FullName);
        Assert.True(user.IsActive);
        Assert.False(user.IsPlatformAdmin);

        user.GrantPlatformAdmin();
        Assert.True(user.IsPlatformAdmin);
        user.Deactivate();
        Assert.False(user.IsActive);
    }

    [Fact]
    public void EnterpriseMembership_EnforcesRankPermissionsOverridesAndPrimaryOwnerProtection()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EnterpriseMembership(Guid.NewGuid(), Guid.NewGuid(), EnterpriseRole.CoOwner, ownershipPercentage: -1m));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new EnterpriseMembership(Guid.NewGuid(), Guid.NewGuid(), EnterpriseRole.CoOwner, ownershipPercentage: 101m));

        var owner = new EnterpriseMembership(Guid.NewGuid(), Guid.NewGuid(), EnterpriseRole.PrimaryOwner, 60m);
        Assert.True(owner.HasPermission(EnterprisePermission.All));
        Assert.Throws<InvalidOperationException>(() => owner.Suspend());
        Assert.Throws<InvalidOperationException>(() =>
            owner.UpdateRoleAndPermissions(EnterpriseRole.Admin, null, EnterprisePermission.None, EnterprisePermission.None));

        var staff = new EnterpriseMembership(
            Guid.NewGuid(), Guid.NewGuid(), EnterpriseRole.Staff,
            ownershipPercentage: null,
            additionalPermissions: EnterprisePermission.AgentWrite,
            revokedPermissions: EnterprisePermission.SlotsWrite);

        Assert.True(staff.HasPermission(EnterprisePermission.CatalogWrite)); // default for Staff
        Assert.True(staff.HasPermission(EnterprisePermission.AgentWrite));   // added override
        Assert.False(staff.HasPermission(EnterprisePermission.SlotsWrite));  // revoked override
        Assert.False(staff.HasPermission(EnterprisePermission.PaymentsWrite));

        staff.Suspend();
        Assert.False(staff.HasPermission(EnterprisePermission.CatalogWrite)); // suspended removes all effective access
        staff.Activate();
        Assert.True(staff.HasPermission(EnterprisePermission.CatalogWrite));
    }

    [Fact]
    public void EnterpriseInvitation_RejectsPrimaryOwnerExpiredAndDoubleAccept()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Throws<InvalidOperationException>(() =>
            new EnterpriseInvitation(Guid.NewGuid(), "a@b.com", EnterpriseRole.PrimaryOwner, "hash", Guid.NewGuid(), now.AddHours(1)));

        var expired = new EnterpriseInvitation(Guid.NewGuid(), "a@b.com", EnterpriseRole.Staff, "hash1", Guid.NewGuid(), now.AddMinutes(-5));
        Assert.False(expired.IsPending(now));
        Assert.Throws<InvalidOperationException>(() => expired.Accept(Guid.NewGuid(), now));

        var invite = new EnterpriseInvitation(Guid.NewGuid(), "  EMP@X.COM ", EnterpriseRole.Manager, "hash2", Guid.NewGuid(), now.AddHours(24));
        Assert.Equal("emp@x.com", invite.Email);
        Assert.True(invite.IsPending(now));

        var userId = Guid.NewGuid();
        invite.Accept(userId, now);
        Assert.False(invite.IsPending(now));
        Assert.Equal(userId, invite.AcceptedByUserId);
        Assert.Throws<InvalidOperationException>(() => invite.Accept(userId, now));
    }

    [Fact]
    public void EnterpriseVerification_StateMachineGuardsSingleDecisionAndRejectionReason()
    {
        var reviewer = Guid.NewGuid();
        var v1 = new EnterpriseVerification(Guid.NewGuid(), Guid.NewGuid(), " cnpj ", "**.***.***/0001-**", "https://docs/1.pdf");
        Assert.Equal("CNPJ", v1.DocumentType);
        Assert.Equal(VerificationStatus.Pending, v1.Status);

        v1.Approve(reviewer);
        Assert.Equal(VerificationStatus.Approved, v1.Status);
        Assert.Throws<InvalidOperationException>(() => v1.Reject(reviewer, "Too late"));

        var v2 = new EnterpriseVerification(Guid.NewGuid(), Guid.NewGuid(), "EIN", "**-***1234", "https://docs/2.pdf");
        Assert.Throws<ArgumentException>(() => v2.Reject(reviewer, "   "));
        v2.Reject(reviewer, "Blurry document");
        Assert.Equal(VerificationStatus.Rejected, v2.Status);
        Assert.Equal("Blurry document", v2.RejectionReason);
        Assert.Throws<InvalidOperationException>(() => v2.Approve(reviewer));
    }

    // ── Multi-Enterprise Application Orchestration ─────────────────────────

    [Fact]
    public async Task OwnerWithMultipleEnterprises_AndEmployeeAcrossMultipleEnterprises_WorksWithRankGuards()
    {
        await using var db = InMemoryGiroDbContext.Create();
        var entService = new EnterpriseService(db, new PrefixSecretProtector());
        var identity = new IdentityAndMembershipService(db, entService);

        // One owner creates TWO enterprises -> becomes PrimaryOwner of both.
        var hotel = await identity.CreateEnterpriseWithOwnerAsync(
            "auth0|owner1", "owner@giro.test", "Owner One",
            new CreateEnterpriseRequest("Sol Hotel", "sol-hotel"), CancellationToken.None);
        var tours = await identity.CreateEnterpriseWithOwnerAsync(
            "auth0|owner1", "owner@giro.test", "Owner One",
            new CreateEnterpriseRequest("Vista Tours", "vista-tours"), CancellationToken.None);

        Assert.True(hotel.IsSuccess && tours.IsSuccess);
        var ownerEnterprises = await identity.ListMyEnterprisesAsync("auth0|owner1", CancellationToken.None);
        Assert.Equal(2, ownerEnterprises.Value!.Count);
        Assert.All(ownerEnterprises.Value!, e => Assert.Equal(EnterpriseRole.PrimaryOwner, e.Role));

        // Owner invites the SAME employee to both enterprises (Staff in hotel, Manager in tours).
        var inviteHotel = await identity.InviteMemberAsync(
            "auth0|owner1", "sol-hotel",
            new InviteMemberRequest("emp@giro.test", EnterpriseRole.Staff), CancellationToken.None);
        var inviteTours = await identity.InviteMemberAsync(
            "auth0|owner1", "vista-tours",
            new InviteMemberRequest("emp@giro.test", EnterpriseRole.Manager), CancellationToken.None);
        Assert.True(inviteHotel.IsSuccess && inviteTours.IsSuccess);

        // Wrong email cannot accept invitation.
        var wrongEmail = await identity.AcceptInvitationAsync(
            "auth0|intruder", "intruder@giro.test", "Intruder",
            inviteHotel.Value!.OneTimeToken, CancellationToken.None);
        Assert.True(wrongEmail.IsFailure);

        // Right employee accepts both invitations and belongs to both enterprises.
        var acceptedHotel = await identity.AcceptInvitationAsync(
            "google-oauth2|emp1", "emp@giro.test", "Employee One",
            inviteHotel.Value.OneTimeToken, CancellationToken.None);
        var acceptedTours = await identity.AcceptInvitationAsync(
            "google-oauth2|emp1", "emp@giro.test", "Employee One",
            inviteTours.Value!.OneTimeToken, CancellationToken.None);
        Assert.True(acceptedHotel.IsSuccess && acceptedTours.IsSuccess);

        var empEnterprises = await identity.ListMyEnterprisesAsync("google-oauth2|emp1", CancellationToken.None);
        Assert.Equal(2, empEnterprises.Value!.Count);

        // Staff can edit products/catalog in sol-hotel, CANNOT edit AI agent or manage members.
        Assert.True(await identity.HasEnterprisePermissionAsync("google-oauth2|emp1", "sol-hotel", EnterprisePermission.CatalogWrite, CancellationToken.None));
        Assert.False(await identity.HasEnterprisePermissionAsync("google-oauth2|emp1", "sol-hotel", EnterprisePermission.AgentWrite, CancellationToken.None));
        Assert.False(await identity.HasEnterprisePermissionAsync("google-oauth2|emp1", "sol-hotel", EnterprisePermission.MembersManage, CancellationToken.None));

        // Manager CAN edit AI agent in vista-tours, CANNOT configure payments or manage members.
        Assert.True(await identity.HasEnterprisePermissionAsync("google-oauth2|emp1", "vista-tours", EnterprisePermission.AgentWrite, CancellationToken.None));
        Assert.False(await identity.HasEnterprisePermissionAsync("google-oauth2|emp1", "vista-tours", EnterprisePermission.PaymentsWrite, CancellationToken.None));

        // Rank escalation guard: owner invites an Admin; Admin cannot invite CoOwner or suspend Owner.
        var inviteAdmin = await identity.InviteMemberAsync(
            "auth0|owner1", "sol-hotel",
            new InviteMemberRequest("admin@giro.test", EnterpriseRole.Admin), CancellationToken.None);
        await identity.AcceptInvitationAsync(
            "auth0|admin1", "admin@giro.test", "Admin One",
            inviteAdmin.Value!.OneTimeToken, CancellationToken.None);

        var escalatedInvite = await identity.InviteMemberAsync(
            "auth0|admin1", "sol-hotel",
            new InviteMemberRequest("co@giro.test", EnterpriseRole.CoOwner), CancellationToken.None);
        Assert.True(escalatedInvite.IsFailure);

        // Document verification flow: only PlatformAdmin can approve.
        var submit = await identity.SubmitVerificationAsync(
            "auth0|owner1", "sol-hotel",
            new SubmitVerificationRequest("CNPJ", "12.345.678/0001-**", "https://storage.example/cnpj.pdf"),
            CancellationToken.None);
        Assert.True(submit.IsSuccess);
        Assert.False(await identity.IsEnterpriseSlugVerifiedAsync("sol-hotel", CancellationToken.None));

        // Non-admin cannot approve.
        var selfApprove = await identity.ReviewVerificationAsync(
            "auth0|owner1", submit.Value!.Id, new ReviewVerificationRequest(true), CancellationToken.None);
        Assert.True(selfApprove.IsFailure);

        // Platform admin approves.
        var platformAdmin = new AppUser("auth0|platform", "ops@giro.test", "Platform Ops", isPlatformAdmin: true);
        db.AppUsers.Add(platformAdmin);
        await db.SaveChangesAsync();

        var approved = await identity.ReviewVerificationAsync(
            "auth0|platform", submit.Value.Id, new ReviewVerificationRequest(true), CancellationToken.None);
        Assert.True(approved.IsSuccess);
        Assert.Equal(VerificationStatus.Approved, approved.Value!.Status);
        Assert.True(await identity.IsEnterpriseSlugVerifiedAsync("sol-hotel", CancellationToken.None));
    }
}
