using System.Security.Cryptography;
using System.Text;
using EliaNomination.Domain.Entities;
using EliaNomination.Domain.Enums;
using EliaNomination.Domain.Services;
using EliaNomination.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EliaNomination.Infrastructure.Persistence;

public static class DatabaseInitializer
{
    public const string DefaultDevApiKey = "elia-dev-api-key-2026";

    public static async Task InitializeAsync(
        EliaDbContext db,
        TimeProvider timeProvider,
        ILogger logger,
        bool seedDemoSchedules = true,
        CancellationToken ct = default)
    {
        await db.Database.EnsureCreatedAsync(ct);

        var nowUtc = timeProvider.GetUtcNow();

        if (!await db.BrpSettings.AnyAsync(ct))
        {
            var validBrpEic = EicCode.CreateFromPrefix15("22XBELGIUMBUYER").Value;
            db.BrpSettings.Add(new BrpSettings
            {
                Id = 1,
                BrpName = "Belgian Industrial Electricity Buyer (BRP)",
                BrpEic = validBrpEic,
                ControlAreaEic = EicCode.EliaControlArea,
                EliaReceiverEic = EicCode.EliaTsoParty,
                SubmissionMode = SubmissionMode.AutoSubmitWithSafetyChecks,
                DefaultRoundingStrategy = RoundingStrategy.CumulativeEnergyPreserving,
                DayAheadGateTimeLocal = new TimeOnly(14, 30),
                AutoSubmitMinutesBeforeGate = 45,
                IntradayFreezeLeadMinutes = 60,
                MaxSafetyDeltaPercent = 35m,
                UpdatedAtUtc = nowUtc
            });
            await db.SaveChangesAsync(ct);
        }

        if (!await db.AccessPoints.AnyAsync(ct))
        {
            var directEliaAp = new AccessPoint
            {
                Ean18Code = Ean18.CreateFromPrefix17("54144880001000001").Value,
                Name = "Antwerp Chemical Site HV (Direct Elia 150kV)",
                ConnectionType = GridConnectionType.DirectElia,
                MinExpectedMw = 2.0m,
                MaxExpectedMw = 120.0m,
                IsDefault = true,
                IsActive = true,
                CreatedAtUtc = nowUtc
            };

            var fluviusGlobalAp = new AccessPoint
            {
                Ean18Code = Ean18.CreateFromPrefix17("54144880002000002").Value,
                Name = "Fluvius Flanders Portfolio (Global Access Point)",
                ConnectionType = GridConnectionType.DsoGlobal,
                DsoName = "Fluvius",
                MinExpectedMw = 0.0m,
                MaxExpectedMw = 80.0m,
                IsDefault = false,
                IsActive = true,
                CreatedAtUtc = nowUtc
            };

            db.AccessPoints.AddRange(directEliaAp, fluviusGlobalAp);
            await db.SaveChangesAsync(ct);
        }

        if (!await db.ApiKeyCredentials.AnyAsync(ct))
        {
            db.ApiKeyCredentials.Add(new ApiKeyCredential
            {
                Name = "Default Trading / ETRM Webhook Key",
                KeyPrefix = DefaultDevApiKey[..8],
                KeySha256Hash = ComputeSha256Hex(DefaultDevApiKey),
                IsActive = true,
                CreatedAtUtc = nowUtc
            });
            await db.SaveChangesAsync(ct);
        }

        if (seedDemoSchedules && !await db.OfftakeSchedules.AnyAsync(ct))
        {
            var settings = await db.BrpSettings.FirstAsync(ct);
            var defaultAp = await db.AccessPoints.FirstAsync(x => x.IsDefault, ct);
            var today = DeliveryDayCalendar.GetBrusselsToday(nowUtc);

            // Seed Today's accepted/confirmed baseline schedule
            var todayHourly = BuildRealisticIndustrialHourlyProfile(baseLoadMw: 24.0m, peakBoostMw: 14.5m, DeliveryDayCalendar.GetDeliveryWindow(today).HourCount);
            var todayNorm = PowerCurveNormalizer.Normalize(today, todayHourly, PowerUnit.MWh, CurveResolution.PT60M, settings.DefaultRoundingStrategy);

            var todaySchedule = new OfftakeSchedule { DeliveryDate = today, AccessPointId = defaultAp.Id, CreatedAtUtc = nowUtc };
            todaySchedule.AddRevision(todayNorm.Points, defaultAp, settings, nowUtc.AddDays(-1), "Seeded Day-Ahead Baseline", "system");
            todaySchedule.RecordEliaAck(1, "A01", "Accepted and confirmed by Elia scheduling platform", nowUtc.AddDays(-1).AddMinutes(2), isGateClosed: true);

            // Seed Tomorrow's Day-Ahead draft/approved schedule ready for submission
            var tomorrow = today.AddDays(1);
            var tomorrowHourly = BuildRealisticIndustrialHourlyProfile(baseLoadMw: 25.2m, peakBoostMw: 16.3m, DeliveryDayCalendar.GetDeliveryWindow(tomorrow).HourCount);
            var tomorrowNorm = PowerCurveNormalizer.Normalize(tomorrow, tomorrowHourly, PowerUnit.MWh, CurveResolution.PT60M, settings.DefaultRoundingStrategy);

            var tomorrowSchedule = new OfftakeSchedule { DeliveryDate = tomorrow, AccessPointId = defaultAp.Id, CreatedAtUtc = nowUtc };
            tomorrowSchedule.AddRevision(tomorrowNorm.Points, defaultAp, settings, nowUtc, "Daily Purchase Feed (EPEX/OTC)", "trading-desk");

            db.OfftakeSchedules.AddRange(todaySchedule, tomorrowSchedule);
            await db.SaveChangesAsync(ct);

            logger.LogInformation("Initialized Elia Nomination database with BRP {BrpEic} and default Access Point {Ean}.",
                settings.BrpEic, defaultAp.Ean18Code);
        }
    }

    private static List<decimal> BuildRealisticIndustrialHourlyProfile(decimal baseLoadMw, decimal peakBoostMw, int hours)
    {
        var list = new List<decimal>(hours);
        for (int h = 0; h < hours; h++)
        {
            // Realistic Belgian industrial shoulder/peak curve (ramp 06:00-08:00, high 08:00-19:00, night baseload)
            double factor = h switch
            {
                >= 8 and <= 18 => 1.0,
                6 or 7 or 19 or 20 => 0.55,
                _ => 0.10
            };
            decimal val = Math.Round(baseLoadMw + peakBoostMw * (decimal)factor, 2);
            list.Add(val);
        }
        return list;
    }

    public static string ComputeSha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes);
    }
}
