using EliaNomination.Domain.Enums;

namespace EliaNomination.Application.Contracts;

public sealed class EliaB2BOptions
{
    public const string SectionName = "EliaB2B";

    public B2BEnvironment Environment { get; set; } = B2BEnvironment.Mock;
    public string EndpointUrl { get; set; } = "http://localhost:5185/b2b/v1/schedules";
    public string SchemasDirectory { get; set; } = "schemas/elia";

    /// <summary>Optional path to X.509 client certificate (.pfx) mounted via K8s Secret / Azure Key Vault CSI.</summary>
    public string? ClientCertificatePfxPath { get; set; }
    public string? ClientCertificatePassword { get; set; }

    /// <summary>In Mock/Dev mode, allow self-signed server TLS certificates; strictly false in Production.</summary>
    public bool AllowUntrustedServerCertificateInDev { get; set; } = true;
    public int CertExpiryWarningDays { get; set; } = 30;
}

public sealed record IngestPurchaseRequest(
    DateOnly DeliveryDate,
    IReadOnlyList<decimal> Values,
    PowerUnit Unit = PowerUnit.MWh,
    CurveResolution Resolution = CurveResolution.PT60M,
    string? AccessPointEan = null,
    RoundingStrategy? RoundingStrategy = null,
    string Channel = "REST_API",
    string Actor = "system",
    string? IdempotencyKey = null,
    bool SubmitImmediatelyIfApproved = false);

public sealed record IngestPurchaseResult(
    Guid ScheduleId,
    Guid RevisionId,
    DateOnly DeliveryDate,
    string AccessPointEan,
    int RevisionNumber,
    string DocumentMrid,
    NominationTimeframe Timeframe,
    ScheduleStatus Status,
    decimal RawTotalMwh,
    decimal NominatedTotalMwh,
    decimal PeakMw,
    string? ValidationWarnings,
    bool WasIdempotentReplay,
    bool SubmittedToElia,
    string? EliaReasonCode,
    string? EliaReasonText);

public sealed record EliaAckParseResult(
    string AckMrid,
    string ReceivedDocumentMrid,
    int ReceivedRevisionNumber,
    bool IsAccepted,
    string ReasonCode,
    string ReasonText);

public sealed record EliaB2BSubmissionOutcome(
    bool IsAccepted,
    bool IsTransportError,
    int? HttpStatusCode,
    string ReasonCode,
    string ReasonText,
    string OutboundXml,
    string OutboundSha256,
    string? InboundXml,
    long DurationMs);

public sealed record ParsedScheduleFile(
    DateOnly DeliveryDate,
    string? DetectedAccessPointEan,
    PowerUnit Unit,
    CurveResolution Resolution,
    IReadOnlyList<decimal> Values,
    string FormatSummary);

public sealed record CertificateHealthStatus(
    bool IsConfigured,
    string? Subject,
    string? Thumbprint,
    DateTimeOffset? NotAfterUtc,
    int? DaysRemaining,
    AlertSeverity Severity,
    string StatusText);

public sealed record LiveAlertNotification(
    Guid AlertId,
    AlertSeverity Severity,
    string Category,
    string Title,
    string Message,
    DateOnly? DeliveryDate,
    Guid? ScheduleId,
    DateTimeOffset CreatedAtUtc);
