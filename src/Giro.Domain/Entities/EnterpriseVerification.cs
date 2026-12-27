using Giro.Domain.Common;
using Giro.Domain.Enums;

namespace Giro.Domain.Entities;

/// <summary>
/// Legal/document verification record for an enterprise before enabling production live payments.
/// </summary>
public sealed class EnterpriseVerification : Entity
{
    private EnterpriseVerification() { }

    public EnterpriseVerification(
        Guid enterpriseId,
        Guid submittedByUserId,
        string documentType,
        string documentNumberMasked,
        string documentFileUrl)
    {
        if (string.IsNullOrWhiteSpace(documentType))
            throw new ArgumentException("Document type is required.", nameof(documentType));
        if (string.IsNullOrWhiteSpace(documentNumberMasked))
            throw new ArgumentException("Masked document number is required.", nameof(documentNumberMasked));
        if (string.IsNullOrWhiteSpace(documentFileUrl))
            throw new ArgumentException("Document file URL is required.", nameof(documentFileUrl));

        EnterpriseId = enterpriseId;
        SubmittedByUserId = submittedByUserId;
        DocumentType = documentType.Trim().ToUpperInvariant();
        DocumentNumberMasked = documentNumberMasked.Trim();
        DocumentFileUrl = documentFileUrl.Trim();
        Status = VerificationStatus.Pending;
    }

    public Guid EnterpriseId { get; private set; }
    public Guid SubmittedByUserId { get; private set; }
    public string DocumentType { get; private set; } = string.Empty;
    public string DocumentNumberMasked { get; private set; } = string.Empty;
    public string DocumentFileUrl { get; private set; } = string.Empty;
    public VerificationStatus Status { get; private set; }
    public Guid? ReviewedByUserId { get; private set; }
    public DateTimeOffset? ReviewedAtUtc { get; private set; }
    public string? RejectionReason { get; private set; }

    public void Approve(Guid reviewerUserId)
    {
        if (Status != VerificationStatus.Pending)
            throw new InvalidOperationException($"Cannot approve a verification in status '{Status}'.");

        Status = VerificationStatus.Approved;
        ReviewedByUserId = reviewerUserId;
        ReviewedAtUtc = DateTimeOffset.UtcNow;
        RejectionReason = null;
        Touch();
    }

    public void Reject(Guid reviewerUserId, string reason)
    {
        if (Status != VerificationStatus.Pending)
            throw new InvalidOperationException($"Cannot reject a verification in status '{Status}'.");
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Rejection reason is required.", nameof(reason));

        Status = VerificationStatus.Rejected;
        ReviewedByUserId = reviewerUserId;
        ReviewedAtUtc = DateTimeOffset.UtcNow;
        RejectionReason = reason.Trim();
        Touch();
    }
}
