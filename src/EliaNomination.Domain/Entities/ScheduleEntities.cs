using EliaNomination.Domain.Enums;
using EliaNomination.Domain.Services;

namespace EliaNomination.Domain.Entities;

public sealed class OfftakeSchedule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateOnly DeliveryDate { get; set; }
    public Guid AccessPointId { get; set; }
    public AccessPoint? AccessPoint { get; set; }

    public int CurrentRevisionNumber { get; set; }
    public int? LastAcceptedRevisionNumber { get; set; }
    public ScheduleStatus Status { get; set; } = ScheduleStatus.Draft;

    /// <summary>Allows an operator to freeze automatic background submission for this specific day/access point.</summary>
    public bool IsAutoSubmitPaused { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();

    public List<OfftakeScheduleRevision> Revisions { get; set; } = [];

    public OfftakeScheduleRevision? GetCurrentRevision() =>
        Revisions.FirstOrDefault(r => r.RevisionNumber == CurrentRevisionNumber);

    public OfftakeScheduleRevision? GetLastAcceptedRevision() =>
        LastAcceptedRevisionNumber.HasValue
            ? Revisions.FirstOrDefault(r => r.RevisionNumber == LastAcceptedRevisionNumber.Value)
            : null;

    /// <summary>
    /// Creates and validates the next revision of this schedule, enforcing DST interval count, 0.1 MW precision,
    /// Access Point sanity bounds, and Intraday locked-quarter preservation.
    /// </summary>
    public OfftakeScheduleRevision AddRevision(
        IReadOnlyList<NormalizedQuarterValue> normalizedPoints,
        AccessPoint accessPoint,
        BrpSettings settings,
        DateTimeOffset nowUtc,
        string sourceDescription,
        string createdBy,
        bool preserveLockedIntradayQuarters = true)
    {
        var window = DeliveryDayCalendar.GetDeliveryWindow(DeliveryDate);
        if (normalizedPoints.Count != window.QuarterCount)
        {
            throw new InvalidOperationException(
                $"Delivery date {DeliveryDate:yyyy-MM-dd} requires {window.QuarterCount} quarter-hourly intervals, got {normalizedPoints.Count}.");
        }

        bool isDayAheadOpen = DeliveryDayCalendar.IsDayAheadOpen(DeliveryDate, nowUtc, settings.DayAheadGateTimeLocal);
        var timeframe = isDayAheadOpen ? NominationTimeframe.DayAhead : NominationTimeframe.Intraday;

        int nextRevNumber = CurrentRevisionNumber + 1;
        var baselineAccepted = GetLastAcceptedRevision();
        var previousRevision = GetCurrentRevision();

        var warnings = new List<string>();
        var quarterEntities = new List<QuarterHourPoint>(window.QuarterCount);

        for (int i = 0; i < window.QuarterCount; i++)
        {
            var slot = window.Slots[i];
            var inputPt = normalizedPoints[i];

            if (!PowerCurveNormalizer.HasValidTenthMwPrecision(inputPt.NominatedMw))
            {
                throw new InvalidOperationException(
                    $"Quarter {slot.Position} ({slot.LocalLabel}) has invalid MW precision {inputPt.NominatedMw} (Elia requires 0.1 MW precision).");
            }

            bool isLocked = timeframe == NominationTimeframe.Intraday &&
                            DeliveryDayCalendar.IsQuarterLockedForIntraday(slot.UtcStart, nowUtc, settings.IntradayFreezeLeadMinutes);

            decimal finalNominatedMw = inputPt.NominatedMw;
            if (isLocked && baselineAccepted is not null)
            {
                var baselinePt = baselineAccepted.Points.FirstOrDefault(p => p.Position == slot.Position);
                if (baselinePt is not null && baselinePt.NominatedMw != inputPt.NominatedMw)
                {
                    if (!preserveLockedIntradayQuarters)
                    {
                        throw new InvalidOperationException(
                            $"Quarter {slot.Position} ({slot.LocalLabel}) is past intraday gate closure and cannot be changed from {baselinePt.NominatedMw:F1} MW to {inputPt.NominatedMw:F1} MW.");
                    }

                    finalNominatedMw = baselinePt.NominatedMw;
                }
            }

            if (finalNominatedMw > accessPoint.MaxExpectedMw)
            {
                warnings.Add($"Q{slot.Position} ({slot.LocalLabel}): {finalNominatedMw:F1} MW exceeds configured max bound ({accessPoint.MaxExpectedMw:F1} MW).");
            }
            else if (finalNominatedMw < accessPoint.MinExpectedMw)
            {
                warnings.Add($"Q{slot.Position} ({slot.LocalLabel}): {finalNominatedMw:F1} MW is below configured min bound ({accessPoint.MinExpectedMw:F1} MW).");
            }

            quarterEntities.Add(new QuarterHourPoint
            {
                Position = slot.Position,
                UtcStart = slot.UtcStart,
                UtcEnd = slot.UtcEnd,
                LocalLabel = slot.LocalLabel,
                RawPurchasedMw = inputPt.RawMw,
                NominatedMw = finalNominatedMw,
                IsLockedIntraday = isLocked
            });
        }

        decimal rawTotalMwh = Math.Round(quarterEntities.Sum(q => q.RawPurchasedMw) * 0.25m, 4);
        decimal nominatedTotalMwh = Math.Round(quarterEntities.Sum(q => q.NominatedMw) * 0.25m, 4);
        decimal peakMw = quarterEntities.Max(q => q.NominatedMw);

        if (previousRevision is not null && previousRevision.NominatedTotalMwh > 0m)
        {
            decimal deltaPct = Math.Abs(nominatedTotalMwh - previousRevision.NominatedTotalMwh)
                               / previousRevision.NominatedTotalMwh * 100m;
            if (deltaPct > settings.MaxSafetyDeltaPercent)
            {
                warnings.Add(
                    $"Total nominated energy changed by {deltaPct:F1}% ({previousRevision.NominatedTotalMwh:F2} -> {nominatedTotalMwh:F2} MWh), exceeding safety threshold ({settings.MaxSafetyDeltaPercent:F1}%).");
            }
        }

        // Summarize warnings cleanly (cap verbose quarter warnings to keep UI/logs crisp)
        string? warningSummary = warnings.Count == 0
            ? null
            : string.Join(" | ", warnings.Take(5)) + (warnings.Count > 5 ? $" (+{warnings.Count - 5} more)" : string.Empty);

        // Elia CIM mRID max length is 35 characters
        string shortAp = accessPoint.Ean18Code.Length >= 6
            ? accessPoint.Ean18Code[^6..]
            : accessPoint.Ean18Code;
        string docMrid = $"OFF-{DeliveryDate:yyyyMMdd}-{shortAp}-R{nextRevNumber:D3}";

        bool hasSafetyWarnings = warnings.Count > 0;
        var initialStatus = ScheduleStatus.Validated;

        if (settings.SubmissionMode == SubmissionMode.ImmediateAutoSubmit ||
            (settings.SubmissionMode == SubmissionMode.AutoSubmitWithSafetyChecks && !hasSafetyWarnings))
        {
            initialStatus = ScheduleStatus.Approved;
        }

        var revision = new OfftakeScheduleRevision
        {
            OfftakeScheduleId = Id,
            RevisionNumber = nextRevNumber,
            DocumentMrid = docMrid,
            Timeframe = timeframe,
            Status = initialStatus,
            SourceDescription = sourceDescription,
            CreatedBy = createdBy,
            ApprovedBy = initialStatus == ScheduleStatus.Approved ? "System (Auto-Policy)" : null,
            ApprovedAtUtc = initialStatus == ScheduleStatus.Approved ? nowUtc : null,
            RawTotalPurchasedMwh = rawTotalMwh,
            NominatedTotalMwh = nominatedTotalMwh,
            PeakMw = peakMw,
            ValidationWarnings = warningSummary,
            CreatedAtUtc = nowUtc,
            Points = quarterEntities
        };

        Revisions.Add(revision);
        CurrentRevisionNumber = nextRevNumber;
        Status = initialStatus;
        Touch(nowUtc);

        return revision;
    }

    public void ApproveCurrentRevision(string approvedBy, DateTimeOffset nowUtc)
    {
        var current = GetCurrentRevision()
            ?? throw new InvalidOperationException("No current revision exists to approve.");

        if (current.Status is ScheduleStatus.Accepted or ScheduleStatus.Confirmed)
        {
            return;
        }

        current.Status = ScheduleStatus.Approved;
        current.ApprovedBy = approvedBy;
        current.ApprovedAtUtc = nowUtc;
        Status = ScheduleStatus.Approved;
        Touch(nowUtc);
    }

    public void MarkSubmitting(int revisionNumber, DateTimeOffset nowUtc)
    {
        var rev = Revisions.First(r => r.RevisionNumber == revisionNumber);
        rev.Status = ScheduleStatus.Submitting;
        rev.SubmittedAtUtc = nowUtc;
        Status = ScheduleStatus.Submitting;
        Touch(nowUtc);
    }

    public void RecordEliaAck(int revisionNumber, string? reasonCode, string? reasonText, DateTimeOffset nowUtc, bool isGateClosed)
    {
        var rev = Revisions.First(r => r.RevisionNumber == revisionNumber);
        var finalState = isGateClosed ? ScheduleStatus.Confirmed : ScheduleStatus.Accepted;
        rev.Status = finalState;
        rev.EliaReasonCode = reasonCode ?? "A01";
        rev.EliaReasonText = reasonText ?? "Message fully accepted";
        rev.AcknowledgedAtUtc = nowUtc;

        LastAcceptedRevisionNumber = revisionNumber;
        if (CurrentRevisionNumber == revisionNumber)
        {
            Status = finalState;
        }
        Touch(nowUtc);
    }

    public void RecordEliaNack(int revisionNumber, string? reasonCode, string? reasonText, DateTimeOffset nowUtc)
    {
        var rev = Revisions.First(r => r.RevisionNumber == revisionNumber);
        rev.Status = ScheduleStatus.RejectedNack;
        rev.EliaReasonCode = reasonCode ?? "A02";
        rev.EliaReasonText = reasonText ?? "Message rejected by Elia B2B validation";
        rev.AcknowledgedAtUtc = nowUtc;

        if (CurrentRevisionNumber == revisionNumber)
        {
            Status = ScheduleStatus.RejectedNack;
        }
        Touch(nowUtc);
    }

    public void RecordTransmissionError(int revisionNumber, string errorMessage, DateTimeOffset nowUtc)
    {
        var rev = Revisions.First(r => r.RevisionNumber == revisionNumber);
        rev.Status = ScheduleStatus.TransmissionError;
        rev.EliaReasonCode = "NET_ERR";
        rev.EliaReasonText = errorMessage;

        if (CurrentRevisionNumber == revisionNumber)
        {
            Status = ScheduleStatus.TransmissionError;
        }
        Touch(nowUtc);
    }

    public void PromoteAcceptedToConfirmedIfGateClosed(DateTimeOffset nowUtc, TimeOnly gateTimeLocal)
    {
        if (Status == ScheduleStatus.Accepted &&
            !DeliveryDayCalendar.IsDayAheadOpen(DeliveryDate, nowUtc, gateTimeLocal))
        {
            Status = ScheduleStatus.Confirmed;
            var current = GetCurrentRevision();
            if (current is { Status: ScheduleStatus.Accepted })
            {
                current.Status = ScheduleStatus.Confirmed;
            }
            Touch(nowUtc);
        }
    }

    private void Touch(DateTimeOffset nowUtc)
    {
        UpdatedAtUtc = nowUtc;
        ConcurrencyToken = Guid.NewGuid();
    }
}

public sealed class OfftakeScheduleRevision
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OfftakeScheduleId { get; set; }
    public OfftakeSchedule? OfftakeSchedule { get; set; }

    public int RevisionNumber { get; set; }
    public string DocumentMrid { get; set; } = string.Empty;
    public NominationTimeframe Timeframe { get; set; }
    public ScheduleStatus Status { get; set; } = ScheduleStatus.Validated;

    public string SourceDescription { get; set; } = string.Empty;
    public string CreatedBy { get; set; } = string.Empty;
    public string? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAtUtc { get; set; }

    public decimal RawTotalPurchasedMwh { get; set; }
    public decimal NominatedTotalMwh { get; set; }
    public decimal PeakMw { get; set; }
    public string? ValidationWarnings { get; set; }

    public string? EliaReasonCode { get; set; }
    public string? EliaReasonText { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? SubmittedAtUtc { get; set; }
    public DateTimeOffset? AcknowledgedAtUtc { get; set; }

    public List<QuarterHourPoint> Points { get; set; } = [];
}

public sealed class QuarterHourPoint
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OfftakeScheduleRevisionId { get; set; }

    public int Position { get; set; }
    public DateTimeOffset UtcStart { get; set; }
    public DateTimeOffset UtcEnd { get; set; }
    public string LocalLabel { get; set; } = string.Empty;

    public decimal RawPurchasedMw { get; set; }
    public decimal NominatedMw { get; set; }
    public bool IsLockedIntraday { get; set; }
}
