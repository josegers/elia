using System.Text.Json;
using EliaNomination.Application.Abstractions;
using EliaNomination.Application.Contracts;
using EliaNomination.Domain.Entities;
using EliaNomination.Domain.Enums;
using EliaNomination.Domain.Services;
using EliaNomination.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EliaNomination.Infrastructure.Services;

public sealed class NominationOrchestrator(
    EliaDbContext db,
    IEliaXmlService xmlService,
    IEliaB2BClient b2bClient,
    IAlertBroadcaster alertBroadcaster,
    IDistributedLeaseManager leaseManager,
    IOptions<EliaB2BOptions> b2bOptions,
    TimeProvider timeProvider,
    ILogger<NominationOrchestrator> logger) : INominationOrchestrator
{
    public async Task<IngestPurchaseResult> IngestPurchaseAsync(
        IngestPurchaseRequest request,
        CancellationToken ct = default)
    {
        var nowUtc = timeProvider.GetUtcNow();

        // 1. Check IdempotencyKey if supplied
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            var existingRecord = await db.PurchaseIngestionRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.IdempotencyKey == request.IdempotencyKey, ct);

            if (existingRecord is not null)
            {
                var replayRev = await db.OfftakeScheduleRevisions
                    .Include(r => r.OfftakeSchedule)
                    .FirstAsync(r => r.Id == existingRecord.ResultingRevisionId, ct);

                return new IngestPurchaseResult(
                    replayRev.OfftakeScheduleId,
                    replayRev.Id,
                    existingRecord.DeliveryDate,
                    existingRecord.AccessPointEan,
                    replayRev.RevisionNumber,
                    replayRev.DocumentMrid,
                    replayRev.Timeframe,
                    replayRev.Status,
                    replayRev.RawTotalPurchasedMwh,
                    replayRev.NominatedTotalMwh,
                    replayRev.PeakMw,
                    replayRev.ValidationWarnings,
                    WasIdempotentReplay: true,
                    SubmittedToElia: replayRev.Status is ScheduleStatus.Accepted or ScheduleStatus.Confirmed,
                    replayRev.EliaReasonCode,
                    replayRev.EliaReasonText);
            }
        }

        var settings = await db.BrpSettings.FirstAsync(ct);

        // 2. Resolve AccessPoint
        AccessPoint accessPoint;
        if (!string.IsNullOrWhiteSpace(request.AccessPointEan))
        {
            accessPoint = await db.AccessPoints
                .FirstOrDefaultAsync(a => a.Ean18Code == request.AccessPointEan.Trim() && a.IsActive, ct)
                ?? throw new InvalidOperationException($"No active Access Point found for EAN-18 '{request.AccessPointEan}'.");
        }
        else
        {
            accessPoint = await db.AccessPoints
                .OrderByDescending(a => a.IsDefault)
                .FirstOrDefaultAsync(a => a.IsActive, ct)
                ?? throw new InvalidOperationException("No active Access Points configured.");
        }

        // 3. Normalize purchase curve to quarter-hourly 0.1 MW
        var rounding = request.RoundingStrategy ?? settings.DefaultRoundingStrategy;
        var normalized = PowerCurveNormalizer.Normalize(
            request.DeliveryDate,
            request.Values,
            request.Unit,
            request.Resolution,
            rounding);

        // 4. Load or create OfftakeSchedule aggregate
        var schedule = await db.OfftakeSchedules
            .Include(s => s.Revisions)
            .ThenInclude(r => r.Points)
            .FirstOrDefaultAsync(s => s.DeliveryDate == request.DeliveryDate && s.AccessPointId == accessPoint.Id, ct);

        if (schedule is null)
        {
            schedule = new OfftakeSchedule
            {
                DeliveryDate = request.DeliveryDate,
                AccessPointId = accessPoint.Id,
                CreatedAtUtc = nowUtc
            };
            db.OfftakeSchedules.Add(schedule);
        }

        string sourceDesc = $"{request.Channel} ({request.Resolution} {request.Unit}, {rounding})";
        var revision = schedule.AddRevision(
            normalized.Points,
            accessPoint,
            settings,
            nowUtc,
            sourceDesc,
            request.Actor);

        db.OfftakeScheduleRevisions.Add(revision);
        db.PurchaseIngestionRecords.Add(new PurchaseIngestionRecord
        {
            IdempotencyKey = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim(),
            DeliveryDate = request.DeliveryDate,
            AccessPointEan = accessPoint.Ean18Code,
            OriginalUnit = request.Unit,
            OriginalResolution = request.Resolution,
            Channel = request.Channel,
            RawPayloadJson = JsonSerializer.Serialize(new { request.DeliveryDate, request.Unit, request.Resolution, request.Values }),
            ResultingRevisionId = revision.Id,
            IngestedAtUtc = nowUtc
        });

        await db.SaveChangesAsync(ct);

        if (!string.IsNullOrWhiteSpace(revision.ValidationWarnings))
        {
            await RaiseAlertAsync(
                AlertSeverity.Warning,
                "SAFETY_CHECK",
                $"Safety check paused auto-approval for {request.DeliveryDate:yyyy-MM-dd} (v{revision.RevisionNumber})",
                revision.ValidationWarnings,
                request.DeliveryDate,
                schedule.Id,
                ct);
        }

        await alertBroadcaster.BroadcastScheduleStateChangedAsync(schedule.Id, schedule.DeliveryDate, ct);

        bool submitted = false;
        if ((request.SubmitImmediatelyIfApproved || settings.SubmissionMode == SubmissionMode.ImmediateAutoSubmit) &&
            revision.Status == ScheduleStatus.Approved &&
            !schedule.IsAutoSubmitPaused)
        {
            await SubmitCurrentRevisionAsync(schedule.Id, request.Actor, ct);
            submitted = true;
            await db.Entry(revision).ReloadAsync(ct);
        }

        return new IngestPurchaseResult(
            schedule.Id,
            revision.Id,
            schedule.DeliveryDate,
            accessPoint.Ean18Code,
            revision.RevisionNumber,
            revision.DocumentMrid,
            revision.Timeframe,
            revision.Status,
            revision.RawTotalPurchasedMwh,
            revision.NominatedTotalMwh,
            revision.PeakMw,
            revision.ValidationWarnings,
            WasIdempotentReplay: false,
            SubmittedToElia: submitted,
            revision.EliaReasonCode,
            revision.EliaReasonText);
    }

    public async Task<IngestPurchaseResult> SaveManualOverrideAsync(
        Guid scheduleId,
        IReadOnlyList<decimal> quarterMwValues,
        string actor,
        bool approveAndSubmitNow,
        CancellationToken ct = default)
    {
        var schedule = await db.OfftakeSchedules
            .Include(s => s.AccessPoint)
            .FirstOrDefaultAsync(s => s.Id == scheduleId, ct)
            ?? throw new InvalidOperationException($"Schedule {scheduleId} not found.");

        var result = await IngestPurchaseAsync(new IngestPurchaseRequest(
            DeliveryDate: schedule.DeliveryDate,
            Values: quarterMwValues,
            Unit: PowerUnit.MW,
            Resolution: CurveResolution.PT15M,
            AccessPointEan: schedule.AccessPoint!.Ean18Code,
            RoundingStrategy: RoundingStrategy.MidpointAwayFromZero,
            Channel: "MANUAL_UI",
            Actor: actor,
            SubmitImmediatelyIfApproved: false), ct);

        if (approveAndSubmitNow)
        {
            await ApproveAndOptionallySubmitAsync(scheduleId, actor, submitNow: true, ct);
            var latestRev = await db.OfftakeScheduleRevisions
                .AsNoTracking()
                .FirstAsync(r => r.Id == result.RevisionId, ct);

            return result with
            {
                Status = latestRev.Status,
                SubmittedToElia = true,
                EliaReasonCode = latestRev.EliaReasonCode,
                EliaReasonText = latestRev.EliaReasonText
            };
        }

        return result;
    }

    public async Task<EliaB2BSubmissionOutcome?> ApproveAndOptionallySubmitAsync(
        Guid scheduleId,
        string approvedBy,
        bool submitNow,
        CancellationToken ct = default)
    {
        var nowUtc = timeProvider.GetUtcNow();
        var schedule = await db.OfftakeSchedules
            .Include(s => s.Revisions)
            .FirstOrDefaultAsync(s => s.Id == scheduleId, ct)
            ?? throw new InvalidOperationException($"Schedule {scheduleId} not found.");

        schedule.ApproveCurrentRevision(approvedBy, nowUtc);
        await db.SaveChangesAsync(ct);
        await alertBroadcaster.BroadcastScheduleStateChangedAsync(schedule.Id, schedule.DeliveryDate, ct);

        if (submitNow)
        {
            return await SubmitCurrentRevisionAsync(scheduleId, approvedBy, ct);
        }

        return null;
    }

    public async Task<EliaB2BSubmissionOutcome> SubmitCurrentRevisionAsync(
        Guid scheduleId,
        string triggeredBy,
        CancellationToken ct = default)
    {
        // Acquire per-schedule distributed lease so concurrent pods/clicks cannot double-submit
        string leaseKey = $"submit-schedule-{scheduleId:N}";
        string instanceId = $"{Environment.MachineName}-{Guid.NewGuid():N}";
        if (!await leaseManager.TryAcquireOrRenewAsync(leaseKey, instanceId, TimeSpan.FromSeconds(30), ct))
        {
            throw new InvalidOperationException("Another submission is currently in progress for this schedule.");
        }

        try
        {
            return await ExecuteSubmissionUnderLeaseAsync(scheduleId, triggeredBy, ct);
        }
        finally
        {
            await leaseManager.ReleaseAsync(leaseKey, instanceId, CancellationToken.None);
        }
    }

    private async Task<EliaB2BSubmissionOutcome> ExecuteSubmissionUnderLeaseAsync(
        Guid scheduleId,
        string triggeredBy,
        CancellationToken ct)
    {

        var nowUtc = timeProvider.GetUtcNow();
        var settings = await db.BrpSettings.FirstAsync(ct);
        var schedule = await db.OfftakeSchedules
            .Include(s => s.AccessPoint)
            .Include(s => s.Revisions)
            .ThenInclude(r => r.Points)
            .FirstOrDefaultAsync(s => s.Id == scheduleId, ct)
            ?? throw new InvalidOperationException($"Schedule {scheduleId} not found.");

        var currentRev = schedule.GetCurrentRevision()
            ?? throw new InvalidOperationException("Schedule has no revisions to submit.");

        if (currentRev.Status == ScheduleStatus.Validated)
        {
            schedule.ApproveCurrentRevision(triggeredBy, nowUtc);
        }

        schedule.MarkSubmitting(currentRev.RevisionNumber, nowUtc);
        await db.SaveChangesAsync(ct);

        string outboundXml = xmlService.SerializeOfftakeSchedule(
            schedule,
            currentRev,
            schedule.AccessPoint!,
            settings,
            nowUtc);

        var outcome = await b2bClient.SubmitScheduleXmlAsync(currentRev.DocumentMrid, outboundXml, ct);
        var ackNowUtc = timeProvider.GetUtcNow();

        db.B2BMessageAudits.Add(new B2BMessageAudit
        {
            OfftakeScheduleId = schedule.Id,
            OfftakeScheduleRevisionId = currentRev.Id,
            RevisionNumber = currentRev.RevisionNumber,
            DocumentMrid = currentRev.DocumentMrid,
            TargetEndpoint = b2bOptions.Value.EndpointUrl,
            OutboundXml = outcome.OutboundXml,
            OutboundSha256 = outcome.OutboundSha256,
            HttpStatusCode = outcome.HttpStatusCode,
            InboundXml = outcome.InboundXml,
            IsAccepted = outcome.IsAccepted,
            ReasonCode = outcome.ReasonCode,
            ReasonText = outcome.ReasonText,
            DurationMs = outcome.DurationMs,
            SentAtUtc = nowUtc
        });

        if (outcome.IsAccepted)
        {
            bool isGateClosed = !DeliveryDayCalendar.IsDayAheadOpen(schedule.DeliveryDate, ackNowUtc, settings.DayAheadGateTimeLocal)
                                && currentRev.Timeframe == NominationTimeframe.DayAhead;
            schedule.RecordEliaAck(currentRev.RevisionNumber, outcome.ReasonCode, outcome.ReasonText, ackNowUtc, isGateClosed);

            logger.LogInformation(
                "Successfully nominated Offtake Schedule {DocumentMrid} for {Date} ({Mwh} MWh) -> {Status}",
                currentRev.DocumentMrid, schedule.DeliveryDate, currentRev.NominatedTotalMwh, schedule.Status);
        }
        else if (outcome.IsTransportError)
        {
            schedule.RecordTransmissionError(currentRev.RevisionNumber, outcome.ReasonText, ackNowUtc);
            await RaiseAlertAsync(
                AlertSeverity.Critical,
                "TRANSMISSION",
                $"B2B Transmission Failure for {schedule.DeliveryDate:yyyy-MM-dd} (v{currentRev.RevisionNumber})",
                $"{outcome.ReasonCode}: {outcome.ReasonText}. Use B2C Fallback Export if near 14:30 CET gate closure.",
                schedule.DeliveryDate,
                schedule.Id,
                ct);
        }
        else
        {
            schedule.RecordEliaNack(currentRev.RevisionNumber, outcome.ReasonCode, outcome.ReasonText, ackNowUtc);
            await RaiseAlertAsync(
                AlertSeverity.Critical,
                "ELIA_NACK",
                $"Elia Rejected Nomination (NACK) for {schedule.DeliveryDate:yyyy-MM-dd} (v{currentRev.RevisionNumber})",
                $"Elia Reason [{outcome.ReasonCode}]: {outcome.ReasonText}",
                schedule.DeliveryDate,
                schedule.Id,
                ct);
        }

        await db.SaveChangesAsync(ct);
        await alertBroadcaster.BroadcastScheduleStateChangedAsync(schedule.Id, schedule.DeliveryDate, ct);
        return outcome;
    }

    private async Task RaiseAlertAsync(
        AlertSeverity severity,
        string category,
        string title,
        string message,
        DateOnly? deliveryDate,
        Guid? scheduleId,
        CancellationToken ct)
    {
        var alert = new SystemAlert
        {
            Severity = severity,
            Category = category,
            Title = title,
            Message = message,
            RelatedDeliveryDate = deliveryDate,
            RelatedScheduleId = scheduleId,
            CreatedAtUtc = timeProvider.GetUtcNow()
        };
        db.SystemAlerts.Add(alert);
        await db.SaveChangesAsync(ct);

        await alertBroadcaster.BroadcastAlertAsync(new LiveAlertNotification(
            alert.Id,
            alert.Severity,
            alert.Category,
            alert.Title,
            alert.Message,
            alert.RelatedDeliveryDate,
            alert.RelatedScheduleId,
            alert.CreatedAtUtc), ct);
    }
}
