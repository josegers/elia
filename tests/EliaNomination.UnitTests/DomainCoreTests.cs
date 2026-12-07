using EliaNomination.Domain.Entities;
using EliaNomination.Domain.Enums;
using EliaNomination.Domain.Services;
using EliaNomination.Domain.ValueObjects;
using Xunit;

namespace EliaNomination.UnitTests;

public class DomainCoreTests
{
    [Theory]
    [InlineData("10YBE----------2")]
    [InlineData("10X1001A1001A094")]
    public void EicCode_Validates_Official_Elia_Codes(string code)
    {
        var parsed = EicCode.Parse(code);
        Assert.Equal(code, parsed.Value);
    }

    [Fact]
    public void EicCode_Rejects_Invalid_CheckCharacter()
    {
        Assert.False(EicCode.TryParse("10YBE----------3", out _, out var error));
        Assert.Contains("expected '2'", error);
    }

    [Fact]
    public void Ean18_Creates_And_Validates_Gs1_CheckDigit()
    {
        var ean = Ean18.CreateFromPrefix17("54144880001234567");
        Assert.Equal(18, ean.Value.Length);
        Assert.True(Ean18.TryParse(ean.Value, out _, out _));

        char wrongLast = ean.Value[17] == '9' ? '0' : (char)(ean.Value[17] + 1);
        string tampered = ean.Value[..17] + wrongLast;
        Assert.False(Ean18.TryParse(tampered, out _, out _));
    }

    [Fact]
    public void DeliveryDayCalendar_Handles_Normal_Winter_Day_96_Quarters()
    {
        var window = DeliveryDayCalendar.GetDeliveryWindow(new DateOnly(2026, 12, 8));

        Assert.Equal(96, window.QuarterCount);
        Assert.Equal(24, window.HourCount);
        Assert.Equal("2026-12-07T23:00Z/2026-12-08T23:00Z", window.CimTimeInterval);

        var gateUtc = DeliveryDayCalendar.GetDayAheadGateClosureUtc(new DateOnly(2026, 12, 8));
        // 2026-12-07 14:30 CET (UTC+1) = 13:30 UTC
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 13, 30, 0, TimeSpan.Zero), gateUtc);
    }

    [Fact]
    public void DeliveryDayCalendar_Handles_Spring_Dst_92_Quarters()
    {
        // Last Sunday of March 2026: 2026-03-29 (23 hours = 92 quarters)
        var window = DeliveryDayCalendar.GetDeliveryWindow(new DateOnly(2026, 3, 29));

        Assert.Equal(92, window.QuarterCount);
        Assert.Equal(23, window.HourCount);
        Assert.Equal("2026-03-28T23:00Z/2026-03-29T22:00Z", window.CimTimeInterval);
    }

    [Fact]
    public void DeliveryDayCalendar_Handles_Autumn_Dst_100_Quarters_With_2A_2B_Labels()
    {
        // Last Sunday of October 2026: 2026-10-25 (25 hours = 100 quarters)
        var window = DeliveryDayCalendar.GetDeliveryWindow(new DateOnly(2026, 10, 25));

        Assert.Equal(100, window.QuarterCount);
        Assert.Equal(25, window.HourCount);
        Assert.Equal("2026-10-24T22:00Z/2026-10-25T23:00Z", window.CimTimeInterval);
        Assert.Contains(window.Slots, s => s.LocalLabel.StartsWith("02:00A"));
        Assert.Contains(window.Slots, s => s.LocalLabel.StartsWith("02:00B"));
    }

    [Fact]
    public void PowerCurveNormalizer_Preserves_Cumulative_Energy_At_Tenth_Mw_Precision()
    {
        var date = new DateOnly(2026, 12, 8);
        // 24 hours of 10.04 MWh/h = 240.96 MWh total.
        // Simple midpoint rounding rounds every quarter 10.04 MW -> 10.0 MW = 240.00 MWh (loses 0.96 MWh!).
        // CumulativeEnergyPreserving keeps nominated total within 0.025 MWh of 240.96 MWh!
        var hourlyPurchases = Enumerable.Repeat(10.04m, 24).ToList();

        var midpoint = PowerCurveNormalizer.Normalize(
            date, hourlyPurchases, PowerUnit.MWh, CurveResolution.PT60M, RoundingStrategy.MidpointAwayFromZero);
        var preserving = PowerCurveNormalizer.Normalize(
            date, hourlyPurchases, PowerUnit.MWh, CurveResolution.PT60M, RoundingStrategy.CumulativeEnergyPreserving);

        Assert.Equal(240.96m, preserving.RawTotalMwh);
        Assert.Equal(240.00m, midpoint.NominatedTotalMwh);
        Assert.True(Math.Abs(preserving.NominatedTotalMwh - preserving.RawTotalMwh) <= 0.025m);
        Assert.All(preserving.Points, p => Assert.True(PowerCurveNormalizer.HasValidTenthMwPrecision(p.NominatedMw)));
    }

    [Fact]
    public void OfftakeSchedule_Freezes_Past_Quarters_During_Intraday_Revision_And_Flags_Safety_Warnings()
    {
        var deliveryDate = new DateOnly(2026, 12, 8);
        var ap = new AccessPoint
        {
            Ean18Code = Ean18.CreateFromPrefix17("54144880001112223").Value,
            Name = "Antwerp Industrial HV",
            MinExpectedMw = 0m,
            MaxExpectedMw = 50m
        };
        var settings = new BrpSettings
        {
            BrpEic = EicCode.CreateFromPrefix15("22XBELGIUMBUYER").Value,
            SubmissionMode = SubmissionMode.AutoSubmitWithSafetyChecks,
            IntradayFreezeLeadMinutes = 60,
            MaxSafetyDeltaPercent = 35m
        };

        var schedule = new OfftakeSchedule { DeliveryDate = deliveryDate, AccessPointId = ap.Id };

        // Revision 1 submitted Day-Ahead on 2026-12-07 10:00 UTC at flat 20.0 MW
        var daNow = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var rev1Curve = PowerCurveNormalizer.Normalize(
            deliveryDate, Enumerable.Repeat(20.0m, 96).ToList(), PowerUnit.MW, CurveResolution.PT15M);

        var rev1 = schedule.AddRevision(rev1Curve.Points, ap, settings, daNow, "REST API", "api-client");
        Assert.Equal(1, rev1.RevisionNumber);
        Assert.Equal(NominationTimeframe.DayAhead, rev1.Timeframe);
        Assert.Equal(ScheduleStatus.Approved, rev1.Status);

        schedule.MarkSubmitting(1, daNow.AddMinutes(1));
        schedule.RecordEliaAck(1, "A01", "Accepted", daNow.AddMinutes(2), isGateClosed: false);
        Assert.Equal(ScheduleStatus.Accepted, schedule.Status);

        // Revision 2 created Intraday on 2026-12-08 06:00 UTC attempting to raise all 96 quarters to 35.0 MW (+75% delta -> triggers safety warning -> Validated instead of Approved!)
        // Delivery started 2026-12-07 23:00 UTC. At 06:00:00 UTC with 60m lead time,
        // gate closure has passed for all quarters starting <= 07:00:00 UTC (quarters 1..33: 00:00..08:15 CET).
        var idNow = new DateTimeOffset(2026, 12, 8, 6, 0, 0, TimeSpan.Zero);
        var rev2Curve = PowerCurveNormalizer.Normalize(
            deliveryDate, Enumerable.Repeat(35.0m, 96).ToList(), PowerUnit.MW, CurveResolution.PT15M);

        var rev2 = schedule.AddRevision(rev2Curve.Points, ap, settings, idNow, "Intraday Forecast", "operator");
        Assert.Equal(2, rev2.RevisionNumber);
        Assert.Equal(NominationTimeframe.Intraday, rev2.Timeframe);
        // Delta > 35% -> pauses for manual approval!
        Assert.Equal(ScheduleStatus.Validated, rev2.Status);
        Assert.NotNull(rev2.ValidationWarnings);

        // First 33 quarters (00:00..08:15 CET) must remain locked at 20.0 MW, remaining 63 quarters update to 35.0 MW
        Assert.All(rev2.Points.Take(33), p =>
        {
            Assert.True(p.IsLockedIntraday);
            Assert.Equal(20.0m, p.NominatedMw);
        });
        Assert.All(rev2.Points.Skip(33), p =>
        {
            Assert.False(p.IsLockedIntraday);
            Assert.Equal(35.0m, p.NominatedMw);
        });
    }
}
