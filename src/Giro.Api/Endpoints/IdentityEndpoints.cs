using Giro.Api.Security;
using Giro.Application.Features.Identity;
using Giro.Domain.Enums;

namespace Giro.Api.Endpoints;

public static class IdentityEndpoints
{
    public static IEndpointRouteBuilder MapIdentityEndpoints(this IEndpointRouteBuilder app)
    {
        var meGroup = app.MapGroup("/api").WithTags("Identity & Team RBAC");

        meGroup.MapGet("/me", async (HttpContext http, IdentityAndMembershipService identity, CancellationToken ct) =>
        {
            var claims = Auth0ClaimsHelper.GetClaims(http.User);
            if (claims is null)
                return UnauthenticatedResult();

            var result = await identity.EnsureCurrentUserAsync(claims.SubjectId, claims.Email, claims.FullName, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.Problem(statusCode: StatusCodes.Status403Forbidden, detail: result.Error);
        })
        .WithSummary("Get or auto-provision the authenticated Auth0 user profile");

        meGroup.MapGet("/me/enterprises", async (HttpContext http, IdentityAndMembershipService identity, CancellationToken ct) =>
        {
            var claims = Auth0ClaimsHelper.GetClaims(http.User);
            if (claims is null)
                return UnauthenticatedResult();

            var result = await identity.ListMyEnterprisesAsync(claims.SubjectId, ct);
            return Results.Ok(result.Value);
        })
        .WithSummary("List all enterprises the authenticated user owns or works for");

        meGroup.MapPost("/invitations/accept", async (HttpContext http, AcceptInvitationRequest request, IdentityAndMembershipService identity, CancellationToken ct) =>
        {
            var claims = Auth0ClaimsHelper.GetClaims(http.User);
            if (claims is null)
                return UnauthenticatedResult();

            var result = await identity.AcceptInvitationAsync(claims.SubjectId, claims.Email, claims.FullName, request.Token, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.BadRequest(new { error = result.Error });
        })
        .WithSummary("Accept an enterprise invitation token as an employee or co-owner");

        var membersGroup = app.MapGroup("/api/enterprises/{slug}/members").WithTags("Identity & Team RBAC");

        membersGroup.MapGet("/", async (string slug, IdentityAndMembershipService identity, CancellationToken ct) =>
        {
            var result = await identity.ListMembersAsync(slug, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.NotFound(new { error = result.Error });
        })
        .RequireEnterprisePermission(EnterprisePermission.MembersManage)
        .WithSummary("List all owners and employees in an enterprise");

        membersGroup.MapPost("/invitations", async (HttpContext http, string slug, InviteMemberRequest request, IdentityAndMembershipService identity, CancellationToken ct) =>
        {
            var claims = Auth0ClaimsHelper.GetClaims(http.User);
            if (claims is null)
                return UnauthenticatedResult();

            var result = await identity.InviteMemberAsync(claims.SubjectId, slug, request, ct);
            return result.IsSuccess
                ? Results.Created($"/api/enterprises/{slug}/members/invitations/{result.Value!.InvitationId}", result.Value)
                : Results.BadRequest(new { error = result.Error });
        })
        .RequireEnterprisePermission(EnterprisePermission.MembersManage)
        .WithSummary("Invite an employee or co-owner with an assigned rank (returns one-time token)");

        membersGroup.MapPut("/{membershipId:guid}", async (HttpContext http, string slug, Guid membershipId, UpdateMemberRoleRequest request, IdentityAndMembershipService identity, CancellationToken ct) =>
        {
            var claims = Auth0ClaimsHelper.GetClaims(http.User);
            if (claims is null)
                return UnauthenticatedResult();

            var result = await identity.UpdateMemberRoleAsync(claims.SubjectId, slug, membershipId, request, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.BadRequest(new { error = result.Error });
        })
        .RequireEnterprisePermission(EnterprisePermission.MembersManage)
        .WithSummary("Update a member's rank, ownership percentage, or custom permission overrides");

        membersGroup.MapPost("/{membershipId:guid}/suspend", async (HttpContext http, string slug, Guid membershipId, IdentityAndMembershipService identity, CancellationToken ct) =>
        {
            var claims = Auth0ClaimsHelper.GetClaims(http.User);
            if (claims is null)
                return UnauthenticatedResult();

            var result = await identity.SuspendMemberAsync(claims.SubjectId, slug, membershipId, ct);
            return result.IsSuccess
                ? Results.NoContent()
                : Results.BadRequest(new { error = result.Error });
        })
        .RequireEnterprisePermission(EnterprisePermission.MembersManage)
        .WithSummary("Suspend an employee or co-owner membership");

        var verifyGroup = app.MapGroup("/api/enterprises/{slug}/verification").WithTags("Enterprise Verification");

        verifyGroup.MapPost("/", async (HttpContext http, string slug, SubmitVerificationRequest request, IdentityAndMembershipService identity, CancellationToken ct) =>
        {
            var claims = Auth0ClaimsHelper.GetClaims(http.User);
            if (claims is null)
                return UnauthenticatedResult();

            var result = await identity.SubmitVerificationAsync(claims.SubjectId, slug, request, ct);
            return result.IsSuccess
                ? Results.Created($"/api/enterprises/{slug}/verification/{result.Value!.Id}", result.Value)
                : Results.BadRequest(new { error = result.Error });
        })
        .RequireEnterprisePermission(EnterprisePermission.VerificationSubmit)
        .WithSummary("Submit legal/business documents to verify an enterprise for production");

        verifyGroup.MapGet("/", async (string slug, IdentityAndMembershipService identity, CancellationToken ct) =>
        {
            var result = await identity.ListVerificationsAsync(slug, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.NotFound(new { error = result.Error });
        })
        .RequireEnterprisePermission(EnterprisePermission.VerificationSubmit)
        .WithSummary("List verification submissions for an enterprise");

        app.MapPost("/api/admin/verifications/{verificationId:guid}/review", async (HttpContext http, Guid verificationId, ReviewVerificationRequest request, IdentityAndMembershipService identity, CancellationToken ct) =>
        {
            var claims = Auth0ClaimsHelper.GetClaims(http.User);
            if (claims is null)
                return UnauthenticatedResult();

            var result = await identity.ReviewVerificationAsync(claims.SubjectId, verificationId, request, ct);
            return result.IsSuccess
                ? Results.Ok(result.Value)
                : Results.Problem(statusCode: StatusCodes.Status403Forbidden, detail: result.Error);
        })
        .WithTags("Enterprise Verification")
        .WithSummary("Platform admin: approve or reject an enterprise verification document");

        return app;
    }

    private static IResult UnauthenticatedResult() =>
        Results.Problem(
            statusCode: StatusCodes.Status401Unauthorized,
            title: "Unauthorized",
            detail: "Valid Auth0 Bearer token required. Ensure Auth__Enabled=true, Auth0__Domain, and Auth0__Audience are configured.");
}
