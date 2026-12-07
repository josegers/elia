namespace EliaNomination.Domain.Services;

public sealed record DeliveryQuarterSlot(
    int Position,
    DateTimeOffset UtcStart,
    DateTimeOffset UtcEnd,
    string LocalLabel);

public sealed record DeliveryDayWindow(
    DateOnly DeliveryDate,
    DateTimeOffset UtcStart,
    DateTimeOffset UtcEnd,
    int QuarterCount,
    int HourCount,
    IReadOnlyList<DeliveryQuarterSlot> Slots)
{
    /// <summary>
    /// Standard ENTSO-E CIM / ESS UTC time interval string, e.g. "2026-12-07T23:00Z/2026-12-08T23:00Z".
    /// </summary>
    public string CimTimeInterval =>
        $"{UtcStart.UtcDateTime:yyyy-MM-dd'T'HH:mm'Z'}/{UtcEnd.UtcDateTime:yyyy-MM-dd'T'HH:mm'Z'}";
}

/// <summary>
/// Belgian electricity market calendar enforcing Europe/Brussels (CET/CEST) delivery days (00:00–24:00 local),
/// 92/96/100 quarter-hour DST rules, 14:30 CET Day-Ahead gate closure, and Intraday quarter freeze rules.
/// </summary>
public static class DeliveryDayCalendar
{
    public static readonly TimeZoneInfo BrusselsTimeZone = ResolveBrusselsTimeZone();
    public static readonly TimeOnly DefaultDayAheadGateLocal = new(14, 30);

    private static TimeZoneInfo ResolveBrusselsTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Europe/Brussels");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Romance Standard Time");
        }
    }

    public static DateOnly GetBrusselsToday(DateTimeOffset nowUtc)
    {
        var local = TimeZoneInfo.ConvertTime(nowUtc, BrusselsTimeZone);
        return DateOnly.FromDateTime(local.DateTime);
    }

    public static DateTimeOffset ToBrusselsLocal(DateTimeOffset utc) =>
        TimeZoneInfo.ConvertTime(utc, BrusselsTimeZone);

    public static DeliveryDayWindow GetDeliveryWindow(DateOnly deliveryDate)
    {
        var startLocalUnspecified = deliveryDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var endLocalUnspecified = deliveryDate.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

        var startOffset = BrusselsTimeZone.GetUtcOffset(startLocalUnspecified);
        var endOffset = BrusselsTimeZone.GetUtcOffset(endLocalUnspecified);

        var utcStart = new DateTimeOffset(startLocalUnspecified, startOffset).ToUniversalTime();
        var utcEnd = new DateTimeOffset(endLocalUnspecified, endOffset).ToUniversalTime();

        var totalMinutes = (int)Math.Round((utcEnd - utcStart).TotalMinutes);
        int quarterCount = totalMinutes / 15;
        int hourCount = totalMinutes / 60;

        var slots = new List<DeliveryQuarterSlot>(quarterCount);
        bool isAutumnFallback = quarterCount == 100;

        for (int i = 0; i < quarterCount; i++)
        {
            var slotStartUtc = utcStart.AddMinutes(i * 15);
            var slotEndUtc = slotStartUtc.AddMinutes(15);

            var localStart = TimeZoneInfo.ConvertTime(slotStartUtc, BrusselsTimeZone);
            var localEnd = TimeZoneInfo.ConvertTime(slotEndUtc, BrusselsTimeZone);

            string suffix = string.Empty;
            if (isAutumnFallback && localStart.Hour == 2)
            {
                // CEST is UTC+2 (first occurrence 02A), CET is UTC+1 (second occurrence 02B)
                suffix = localStart.Offset.Hours == 2 ? "A" : "B";
            }

            string endText = localEnd.TimeOfDay == TimeSpan.Zero && localEnd.Date > localStart.Date
                ? "24:00"
                : $"{localEnd:HH:mm}{suffix}";

            string label = $"{localStart:HH:mm}{suffix} - {endText}";
            slots.Add(new DeliveryQuarterSlot(i + 1, slotStartUtc, slotEndUtc, label));
        }

        return new DeliveryDayWindow(deliveryDate, utcStart, utcEnd, quarterCount, hourCount, slots);
    }

    public static DateTimeOffset GetDayAheadGateClosureUtc(
        DateOnly deliveryDate,
        TimeOnly? gateTimeLocal = null)
    {
        var gate = gateTimeLocal ?? DefaultDayAheadGateLocal;
        var dMinusOne = deliveryDate.AddDays(-1);
        var gateUnspecified = dMinusOne.ToDateTime(gate, DateTimeKind.Unspecified);
        // 14:30 never falls inside the 02:00-03:00 DST transition window
        var offset = BrusselsTimeZone.GetUtcOffset(gateUnspecified);
        return new DateTimeOffset(gateUnspecified, offset).ToUniversalTime();
    }

    public static bool IsDayAheadOpen(
        DateOnly deliveryDate,
        DateTimeOffset nowUtc,
        TimeOnly? gateTimeLocal = null) =>
        nowUtc < GetDayAheadGateClosureUtc(deliveryDate, gateTimeLocal);

    public static bool IsQuarterLockedForIntraday(
        DateTimeOffset quarterUtcStart,
        DateTimeOffset nowUtc,
        int intradayFreezeLeadMinutes = 60) =>
        nowUtc >= quarterUtcStart.AddMinutes(-intradayFreezeLeadMinutes);
}
