using EliaNomination.Application.Contracts;
using EliaNomination.Domain.Entities;

namespace EliaNomination.Application.Abstractions;

public interface IEliaXmlService
{
    string SerializeOfftakeSchedule(
        OfftakeSchedule schedule,
        OfftakeScheduleRevision revision,
        AccessPoint accessPoint,
        BrpSettings settings,
        DateTimeOffset createdAtUtc);

    void ValidateScheduleXml(string xml);

    EliaAckParseResult ParseAndValidateAcknowledgement(string ackXml);

    string BuildAcknowledgementXml(
        string receivedMrid,
        int receivedRevision,
        string receiverBrpEic,
        bool isAccepted,
        string reasonCode,
        string reasonText,
        DateTimeOffset createdAtUtc);

    string ExportB2CPortalCsv(
        OfftakeSchedule schedule,
        OfftakeScheduleRevision revision,
        AccessPoint accessPoint,
        BrpSettings settings);
}

public interface IEliaB2BClient
{
    Task<EliaB2BSubmissionOutcome> SubmitScheduleXmlAsync(
        string documentMrid,
        string scheduleXml,
        CancellationToken ct = default);

    CertificateHealthStatus GetClientCertificateHealth();
}

public interface IScheduleFileParser
{
    ParsedScheduleFile Parse(string fileName, Stream stream, DateOnly fallbackDeliveryDate);
}

public interface IDistributedLeaseManager
{
    Task<bool> TryAcquireOrRenewAsync(string leaseName, string instanceId, TimeSpan leaseDuration, CancellationToken ct = default);
    Task ReleaseAsync(string leaseName, string instanceId, CancellationToken ct = default);
}

public interface IAlertBroadcaster
{
    Task BroadcastAlertAsync(LiveAlertNotification alert, CancellationToken ct = default);
    Task BroadcastScheduleStateChangedAsync(Guid scheduleId, DateOnly deliveryDate, CancellationToken ct = default);
}

public interface INominationOrchestrator
{
    Task<IngestPurchaseResult> IngestPurchaseAsync(IngestPurchaseRequest request, CancellationToken ct = default);

    Task<IngestPurchaseResult> SaveManualOverrideAsync(
        Guid scheduleId,
        IReadOnlyList<decimal> quarterMwValues,
        string actor,
        bool approveAndSubmitNow,
        CancellationToken ct = default);

    Task<EliaB2BSubmissionOutcome?> ApproveAndOptionallySubmitAsync(
        Guid scheduleId,
        string approvedBy,
        bool submitNow,
        CancellationToken ct = default);

    Task<EliaB2BSubmissionOutcome> SubmitCurrentRevisionAsync(
        Guid scheduleId,
        string triggeredBy,
        CancellationToken ct = default);
}
