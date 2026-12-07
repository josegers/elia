using EliaNomination.Domain.Enums;

namespace EliaNomination.Domain.Entities;

public sealed class B2BMessageAudit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OfftakeScheduleId { get; set; }
    public Guid OfftakeScheduleRevisionId { get; set; }
    public int RevisionNumber { get; set; }
    public string DocumentMrid { get; set; } = string.Empty;

    public string TargetEndpoint { get; set; } = string.Empty;
    public string OutboundXml { get; set; } = string.Empty;
    public string OutboundSha256 { get; set; } = string.Empty;

    public int? HttpStatusCode { get; set; }
    public string? InboundXml { get; set; }
    public bool IsAccepted { get; set; }
    public string? ReasonCode { get; set; }
    public string? ReasonText { get; set; }
    public long DurationMs { get; set; }

    public DateTimeOffset SentAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class PurchaseIngestionRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? IdempotencyKey { get; set; }
    public DateOnly DeliveryDate { get; set; }
    public string AccessPointEan { get; set; } = string.Empty;
    public PowerUnit OriginalUnit { get; set; }
    public CurveResolution OriginalResolution { get; set; }
    public string Channel { get; set; } = string.Empty; // REST_API, FILE_UPLOAD, MANUAL_UI
    public string RawPayloadJson { get; set; } = string.Empty;
    public Guid ResultingRevisionId { get; set; }
    public DateTimeOffset IngestedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ApiKeyCredential
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string KeyPrefix { get; set; } = string.Empty;
    public string KeySha256Hash { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedAtUtc { get; set; }
}

public sealed class SystemAlert
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public AlertSeverity Severity { get; set; }
    public string Category { get; set; } = string.Empty; // GATE_CLOSURE, ELIA_NACK, CERT_EXPIRY, TRANSMISSION
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public DateOnly? RelatedDeliveryDate { get; set; }
    public Guid? RelatedScheduleId { get; set; }
    public bool IsAcknowledged { get; set; }
    public string? AcknowledgedBy { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? AcknowledgedAtUtc { get; set; }
}

public sealed class DistributedJobLease
{
    public string LeaseName { get; set; } = string.Empty;
    public string HolderInstanceId { get; set; } = string.Empty;
    public DateTimeOffset AcquiredAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
}
