using EliaNomination.Application.Abstractions;
using EliaNomination.Application.Contracts;
using EliaNomination.Domain.Entities;
using EliaNomination.Domain.Enums;
using EliaNomination.Domain.Services;
using EliaNomination.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EliaNomination.Infrastructure.Workers;

/// <summary>
/// Background watchdog running across AKS pods via a distributed SQL lease:
/// 1. Auto-submits approved Day-Ahead schedules once within AutoSubmitMinutesBeforeGate (e.g. 13:45 CET before 14:30 CET gate).
/// 2. Auto-submits approved Intraday revisions when AutoSubmitWithSafetyChecks is enabled.
/// 3. Emits escalating SignalR alerts (T-60m, T-30m, T-15m, T-5m) if tomorrow's schedule is missing, unapproved, or NACKed.
/// 4. Promotes Accepted schedules to Confirmed after gate closure passes and monitors mTLS certificate expiry.
/// </summary>
public sealed class GateClosureWatchdogWorker(
    IServiceScopeFactory scopeFactory,
    IDistributedLeaseManager leaseManager,
    IAlertBroadcaster alertBroadcaster,
    Microsoft.Extensions.Configuration.IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<GateClosureWatchdogWorker> logger) : BackgroundService
{
    private const string WatchdogLeaseName = "elia-gate-closure-watchdog";
    private readonly string _instanceId = $"{Environment.MachineName}-{Guid.NewGuid():N}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!bool.TryParse(configuration["Workers:EnableWatchdog"], out bool enabled) || enabled)
        {
            // enabled by default unless explicitly false
        }
        else
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        // Run initial pass shortly after startup
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await leaseManager.TryAcquireOrRenewAsync(WatchdogLeaseName, _instanceId, TimeSpan.FromSeconds(45), stoppingToken))
                {
                    await RunEvaluationCycleAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error during Elia Gate-Closure Watchdog evaluation cycle.");
            }

            await timer.WaitForNextTickAsync(stoppingToken);
        }
    }

    public async Task RunEvaluationCycleAsync(CancellationToken ct = default)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<EliaDbContext>();
        var orchestrator = scope.ServiceProvider.GetRequiredService<INominationOrchestrator>();
        var b2bClient = scope.ServiceProvider.GetRequiredService<IEliaB2BClient>();

        var settings = await db.BrpSettings.FirstOrDefaultAsync(ct);
        if (settings is null) return;

        var nowUtc = timeProvider.GetUtcNow();
        var brusselsToday = DeliveryDayCalendar.GetBrusselsToday(nowUtc);
        var tomorrow = brusselsToday.AddDays(1);
        var tomorrowGateUtc = DeliveryDayCalendar.GetDayAheadGateClosureUtc(tomorrow, settings.DayAheadGateTimeLocal);
        var minutesToTomorrowGate = (tomorrowGateUtc - nowUtc).TotalMinutes;

        var activeAccessPoints = await db.AccessPoints.Where(a => a.IsActive).ToListAsync(ct);
        var relevantSchedules = await db.OfftakeSchedules
            .Include(s => s.Revisions)
            .Where(s => s.DeliveryDate == brusselsToday || s.DeliveryDate == tomorrow)
            .ToListAsync(ct);

        // 1. Promote Accepted Day-Ahead schedules whose gate closure has passed to Confirmed
        bool dirty = false;
        foreach (var sched in relevantSchedules.Where(s => s.Status == ScheduleStatus.Accepted))
        {
            var prev = sched.Status;
            sched.PromoteAcceptedToConfirmedIfGateClosed(nowUtc, settings.DayAheadGateTimeLocal);
            if (sched.Status != prev)
            {
                dirty = true;
            }
        }
        if (dirty)
        {
            await db.SaveChangesAsync(ct);
        }

        // 2. Auto-submit approved schedules when policy & cutoff window match
        if (settings.SubmissionMode is SubmissionMode.AutoSubmitWithSafetyChecks or SubmissionMode.ImmediateAutoSubmit)
        {
            foreach (var sched in relevantSchedules.Where(s =>
                         !s.IsAutoSubmitPaused &&
                         s.Status is ScheduleStatus.Approved or ScheduleStatus.TransmissionError))
            {
                var currentRev = sched.GetCurrentRevision();
                if (currentRev is null) continue;

                bool shouldSubmitDayAhead =
                    sched.DeliveryDate == tomorrow &&
                    minutesToTomorrowGate > 0 &&
                    minutesToTomorrowGate <= settings.AutoSubmitMinutesBeforeGate;

                bool shouldSubmitIntraday =
                    currentRev.Timeframe == NominationTimeframe.Intraday &&
                    sched.Status == ScheduleStatus.Approved;

                if (shouldSubmitDayAhead || shouldSubmitIntraday || settings.SubmissionMode == SubmissionMode.ImmediateAutoSubmit)
                {
                    logger.LogInformation("Watchdog auto-submitting schedule {ScheduleId} ({Date}, v{Rev})",
                        sched.Id, sched.DeliveryDate, sched.CurrentRevisionNumber);
                    await orchestrator.SubmitCurrentRevisionAsync(sched.Id, "Watchdog (Auto-Submit)", ct);
                }
            }
        }

        // 3. Pre-gate-closure deadline alerts (T-60m, T-30m, T-15m, T-5m before 14:30 CET)
        if (minutesToTomorrowGate is > 0 and <= 60)
        {
            string bucket = minutesToTomorrowGate switch
            {
                <= 5 => "T-5m",
                <= 15 => "T-15m",
                <= 30 => "T-30m",
                _ => "T-60m"
            };
            var severity = minutesToTomorrowGate <= 15 ? AlertSeverity.Critical : AlertSeverity.Warning;

            foreach (var ap in activeAccessPoints)
            {
                var tomorrowSched = relevantSchedules.FirstOrDefault(s => s.DeliveryDate == tomorrow && s.AccessPointId == ap.Id);
                bool isHealthy = tomorrowSched is { Status: ScheduleStatus.Accepted or ScheduleStatus.Confirmed };
                if (isHealthy) continue;

                string stateDesc = tomorrowSched is null
                    ? "MISSING (no purchase curve ingested yet)"
                    : $"in state {tomorrowSched.Status}";

                string alertTitle = $"[{bucket} Gate Warning] Tomorrow ({tomorrow:yyyy-MM-dd}) Offtake Nomination {stateDesc}";
                bool alreadyRaised = await db.SystemAlerts.AnyAsync(a =>
                    a.Category == "GATE_CLOSURE" &&
                    a.RelatedDeliveryDate == tomorrow &&
                    a.Title == alertTitle &&
                    !a.IsAcknowledged, ct);

                if (!alreadyRaised)
                {
                    var alert = new SystemAlert
                    {
                        Severity = severity,
                        Category = "GATE_CLOSURE",
                        Title = alertTitle,
                        Message = $"Access Point {ap.Name} ({ap.Ean18Code}) is {stateDesc} with {minutesToTomorrowGate:F0} minutes left until 14:30 CET Day-Ahead gate closure!",
                        RelatedDeliveryDate = tomorrow,
                        RelatedScheduleId = tomorrowSched?.Id,
                        CreatedAtUtc = nowUtc
                    };
                    db.SystemAlerts.Add(alert);
                    await db.SaveChangesAsync(ct);

                    await alertBroadcaster.BroadcastAlertAsync(new LiveAlertNotification(
                        alert.Id, alert.Severity, alert.Category, alert.Title, alert.Message,
                        alert.RelatedDeliveryDate, alert.RelatedScheduleId, alert.CreatedAtUtc), ct);
                }
            }
        }

        // 4. mTLS client certificate expiry check
        var certHealth = b2bClient.GetClientCertificateHealth();
        if (certHealth.Severity is AlertSeverity.Warning or AlertSeverity.Critical)
        {
            bool certAlertExists = await db.SystemAlerts.AnyAsync(a =>
                a.Category == "CERT_EXPIRY" &&
                !a.IsAcknowledged &&
                a.CreatedAtUtc >= nowUtc.AddHours(-12), ct);

            if (!certAlertExists)
            {
                var alert = new SystemAlert
                {
                    Severity = certHealth.Severity,
                    Category = "CERT_EXPIRY",
                    Title = "Elia B2B mTLS Certificate Health Alert",
                    Message = certHealth.StatusText,
                    CreatedAtUtc = nowUtc
                };
                db.SystemAlerts.Add(alert);
                await db.SaveChangesAsync(ct);

                await alertBroadcaster.BroadcastAlertAsync(new LiveAlertNotification(
                    alert.Id, alert.Severity, alert.Category, alert.Title, alert.Message, null, null, alert.CreatedAtUtc), ct);
            }
        }
    }
}
