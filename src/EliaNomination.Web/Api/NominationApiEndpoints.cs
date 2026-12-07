using System.Text;
using System.Text.Json.Serialization;
using EliaNomination.Application.Abstractions;
using EliaNomination.Application.Contracts;
using EliaNomination.Domain.Enums;
using EliaNomination.Domain.Services;
using EliaNomination.Infrastructure.EliaB2B;
using EliaNomination.Infrastructure.Persistence;
using EliaNomination.Web.Security;
using Microsoft.EntityFrameworkCore;

namespace EliaNomination.Web.Api;

public sealed record ApiPurchaseRequestDto(
    DateOnly DeliveryDate,
    IReadOnlyList<decimal> Values,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] PowerUnit Unit = PowerUnit.MWh,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] CurveResolution Resolution = CurveResolution.PT60M,
    string? AccessPointEan = null,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] RoundingStrategy? RoundingStrategy = null,
    bool SubmitImmediatelyIfApproved = false);

public static class NominationApiEndpoints
{
    public static IEndpointRouteBuilder MapNominationApiEndpoints(this IEndpointRouteBuilder app)
    {
        // AKS Liveness & Readiness Probes
        app.MapGet("/health/live", () => Results.Ok(new { status = "Live" }));
        app.MapGet("/health/ready", async (EliaDbContext db, CancellationToken ct) =>
        {
            bool canConnect = await db.Database.CanConnectAsync(ct);
            return canConnect
                ? Results.Ok(new { status = "Ready", database = "Connected" })
                : Results.Json(new { status = "Unhealthy", database = "Disconnected" }, statusCode: 503);
        });

        // Built-in local dev Mock Elia B2B endpoint so single-command 'dotnet run' works out of the box
        app.MapPost("/mock-elia/b2b/v1/schedules", async (HttpContext ctx, MockEliaB2BProcessor processor) =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            string xml = await reader.ReadToEndAsync(ctx.RequestAborted);
            string? forceNack = ctx.Request.Headers["X-Mock-Force-Nack"].FirstOrDefault();
            var result = processor.ProcessScheduleSubmission(xml, forceNack);
            return Results.Content(result.AcknowledgementXml, "application/xml", Encoding.UTF8, result.HttpStatusCode);
        });

        // 1-Click B2C Fallback CSV & B2B CIM XML file download routes for Blazor operators
        var downloads = app.MapGroup("/downloads/schedules");
        downloads.MapGet("/{id:guid}/b2c-csv", async (
            Guid id,
            int? rev,
            EliaDbContext db,
            IEliaXmlService xmlService,
            CancellationToken ct) =>
        {
            var schedule = await db.OfftakeSchedules
                .Include(s => s.AccessPoint)
                .Include(s => s.Revisions)
                .ThenInclude(r => r.Points)
                .FirstOrDefaultAsync(s => s.Id == id, ct);

            if (schedule is null) return Results.NotFound();
            var targetRev = rev.HasValue
                ? schedule.Revisions.FirstOrDefault(r => r.RevisionNumber == rev.Value)
                : schedule.GetCurrentRevision();
            if (targetRev is null) return Results.NotFound();

            var settings = await db.BrpSettings.FirstAsync(ct);
            string csv = xmlService.ExportB2CPortalCsv(schedule, targetRev, schedule.AccessPoint!, settings);
            string fileName = $"Elia_B2C_Offtake_{schedule.DeliveryDate:yyyyMMdd}_{schedule.AccessPoint!.Ean18Code}_v{targetRev.RevisionNumber}.csv";
            return Results.File(Encoding.UTF8.GetBytes(csv), "text/csv", fileName);
        });

        downloads.MapGet("/{id:guid}/b2b-xml", async (
            Guid id,
            int? rev,
            EliaDbContext db,
            IEliaXmlService xmlService,
            TimeProvider timeProvider,
            CancellationToken ct) =>
        {
            var schedule = await db.OfftakeSchedules
                .Include(s => s.AccessPoint)
                .Include(s => s.Revisions)
                .ThenInclude(r => r.Points)
                .FirstOrDefaultAsync(s => s.Id == id, ct);

            if (schedule is null) return Results.NotFound();
            var targetRev = rev.HasValue
                ? schedule.Revisions.FirstOrDefault(r => r.RevisionNumber == rev.Value)
                : schedule.GetCurrentRevision();
            if (targetRev is null) return Results.NotFound();

            var settings = await db.BrpSettings.FirstAsync(ct);
            string xml = xmlService.SerializeOfftakeSchedule(schedule, targetRev, schedule.AccessPoint!, settings, timeProvider.GetUtcNow());
            string fileName = $"{targetRev.DocumentMrid}.xml";
            return Results.File(Encoding.UTF8.GetBytes(xml), "application/xml", fileName);
        });

        // Inbound REST API v1 (/api/v1/*) protected by X-Api-Key
        var v1 = app.MapGroup("/api/v1")
            .AddEndpointFilter<ApiKeyEndpointFilter>();

        v1.MapGet("/access-points", async (EliaDbContext db, CancellationToken ct) =>
        {
            var list = await db.AccessPoints
                .AsNoTracking()
                .OrderByDescending(a => a.IsDefault)
                .ThenBy(a => a.Name)
                .Select(a => new
                {
                    a.Id,
                    a.Ean18Code,
                    a.Name,
                    ConnectionType = a.ConnectionType.ToString(),
                    a.DsoName,
                    a.MinExpectedMw,
                    a.MaxExpectedMw,
                    a.IsDefault,
                    a.IsActive
                })
                .ToListAsync(ct);
            return Results.Ok(list);
        });

        v1.MapPost("/purchases", async (
            ApiPurchaseRequestDto body,
            HttpContext httpContext,
            INominationOrchestrator orchestrator,
            CancellationToken ct) =>
        {
            try
            {
                string? idempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
                string clientName = httpContext.Items["ApiClientName"]?.ToString() ?? "rest-api";

                var result = await orchestrator.IngestPurchaseAsync(new IngestPurchaseRequest(
                    DeliveryDate: body.DeliveryDate,
                    Values: body.Values,
                    Unit: body.Unit,
                    Resolution: body.Resolution,
                    AccessPointEan: body.AccessPointEan,
                    RoundingStrategy: body.RoundingStrategy,
                    Channel: "REST_API",
                    Actor: clientName,
                    IdempotencyKey: idempotencyKey,
                    SubmitImmediatelyIfApproved: body.SubmitImmediatelyIfApproved), ct);

                return Results.Ok(result);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        v1.MapPost("/purchases/upload", async (
            HttpRequest request,
            DateOnly? deliveryDate,
            string? accessPointEan,
            bool? submitImmediately,
            IScheduleFileParser fileParser,
            INominationOrchestrator orchestrator,
            TimeProvider timeProvider,
            CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
            {
                return Results.BadRequest(new { error = "Multipart form upload expected." });
            }

            var form = await request.ReadFormAsync(ct);
            var file = form.Files.FirstOrDefault();
            if (file is null || file.Length == 0)
            {
                return Results.BadRequest(new { error = "No schedule file attached." });
            }

            try
            {
                var fallbackDate = deliveryDate ?? DeliveryDayCalendar.GetBrusselsToday(timeProvider.GetUtcNow()).AddDays(1);
                await using var stream = file.OpenReadStream();
                var parsed = fileParser.Parse(file.FileName, stream, fallbackDate);

                var result = await orchestrator.IngestPurchaseAsync(new IngestPurchaseRequest(
                    DeliveryDate: parsed.DeliveryDate,
                    Values: parsed.Values,
                    Unit: parsed.Unit,
                    Resolution: parsed.Resolution,
                    AccessPointEan: accessPointEan ?? parsed.DetectedAccessPointEan,
                    Channel: $"API_FILE ({file.FileName})",
                    Actor: "api-file-upload",
                    SubmitImmediatelyIfApproved: submitImmediately ?? false), ct);

                return Results.Ok(result);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).DisableAntiforgery();

        v1.MapGet("/schedules", async (
            DateOnly? from,
            DateOnly? to,
            EliaDbContext db,
            TimeProvider timeProvider,
            CancellationToken ct) =>
        {
            var today = DeliveryDayCalendar.GetBrusselsToday(timeProvider.GetUtcNow());
            var startDate = from ?? today.AddDays(-1);
            var endDate = to ?? today.AddDays(7);

            var schedules = await db.OfftakeSchedules
                .AsNoTracking()
                .Include(s => s.AccessPoint)
                .Include(s => s.Revisions)
                .Where(s => s.DeliveryDate >= startDate && s.DeliveryDate <= endDate)
                .OrderBy(s => s.DeliveryDate)
                .ToListAsync(ct);

            var dto = schedules.Select(s =>
            {
                var rev = s.GetCurrentRevision();
                return new
                {
                    s.Id,
                    s.DeliveryDate,
                    AccessPointEan = s.AccessPoint?.Ean18Code,
                    AccessPointName = s.AccessPoint?.Name,
                    Status = s.Status.ToString(),
                    s.CurrentRevisionNumber,
                    s.LastAcceptedRevisionNumber,
                    DocumentMrid = rev?.DocumentMrid,
                    Timeframe = rev?.Timeframe.ToString(),
                    NominatedTotalMwh = rev?.NominatedTotalMwh ?? 0m,
                    PeakMw = rev?.PeakMw ?? 0m,
                    EliaReasonCode = rev?.EliaReasonCode,
                    EliaReasonText = rev?.EliaReasonText,
                    s.UpdatedAtUtc
                };
            });

            return Results.Ok(dto);
        });

        v1.MapGet("/schedules/{id:guid}", async (Guid id, EliaDbContext db, CancellationToken ct) =>
        {
            var s = await db.OfftakeSchedules
                .AsNoTracking()
                .Include(x => x.AccessPoint)
                .Include(x => x.Revisions)
                .ThenInclude(r => r.Points)
                .FirstOrDefaultAsync(x => x.Id == id, ct);

            if (s is null) return Results.NotFound();
            var rev = s.GetCurrentRevision();

            return Results.Ok(new
            {
                s.Id,
                s.DeliveryDate,
                AccessPointEan = s.AccessPoint?.Ean18Code,
                AccessPointName = s.AccessPoint?.Name,
                Status = s.Status.ToString(),
                s.CurrentRevisionNumber,
                s.LastAcceptedRevisionNumber,
                CurrentRevision = rev is null ? null : new
                {
                    rev.RevisionNumber,
                    rev.DocumentMrid,
                    Timeframe = rev.Timeframe.ToString(),
                    Status = rev.Status.ToString(),
                    rev.RawTotalPurchasedMwh,
                    rev.NominatedTotalMwh,
                    rev.PeakMw,
                    rev.ValidationWarnings,
                    rev.EliaReasonCode,
                    rev.EliaReasonText,
                    Points = rev.Points.OrderBy(p => p.Position).Select(p => new
                    {
                        p.Position,
                        p.LocalLabel,
                        p.UtcStart,
                        p.UtcEnd,
                        p.RawPurchasedMw,
                        p.NominatedMw,
                        p.IsLockedIntraday
                    })
                }
            });
        });

        v1.MapPost("/schedules/{id:guid}/submit", async (
            Guid id,
            HttpContext httpContext,
            INominationOrchestrator orchestrator,
            CancellationToken ct) =>
        {
            try
            {
                string actor = httpContext.Items["ApiClientName"]?.ToString() ?? "rest-api";
                var outcome = await orchestrator.SubmitCurrentRevisionAsync(id, actor, ct);
                return Results.Ok(new
                {
                    outcome.IsAccepted,
                    outcome.IsTransportError,
                    outcome.HttpStatusCode,
                    outcome.ReasonCode,
                    outcome.ReasonText,
                    outcome.OutboundSha256,
                    outcome.DurationMs
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        return app;
    }
}
