using EliaNomination.Domain.Enums;

namespace EliaNomination.Domain.Services;

public sealed record NormalizedQuarterValue(
    int Position,
    decimal RawMw,
    decimal NominatedMw);

public sealed record NormalizedCurveResult(
    DateOnly DeliveryDate,
    IReadOnlyList<NormalizedQuarterValue> Points,
    decimal RawTotalMwh,
    decimal NominatedTotalMwh,
    decimal PeakNominatedMw);

/// <summary>
/// Converts upstream electricity purchase data (MW, MWh, kW, kWh in PT15M or PT60M resolution)
/// into Elia-compliant quarter-hourly MW curves rounded to 0.1 MW precision.
/// </summary>
public static class PowerCurveNormalizer
{
    public static NormalizedCurveResult Normalize(
        DateOnly deliveryDate,
        IReadOnlyList<decimal> inputValues,
        PowerUnit unit,
        CurveResolution resolution,
        RoundingStrategy roundingStrategy = RoundingStrategy.MidpointAwayFromZero)
    {
        ArgumentNullException.ThrowIfNull(inputValues);

        var window = DeliveryDayCalendar.GetDeliveryWindow(deliveryDate);
        int expectedCount = resolution switch
        {
            CurveResolution.PT15M => window.QuarterCount,
            CurveResolution.PT60M => window.HourCount,
            _ => throw new ArgumentOutOfRangeException(nameof(resolution))
        };

        if (inputValues.Count != expectedCount)
        {
            throw new ArgumentException(
                $"Delivery date {deliveryDate:yyyy-MM-dd} requires {expectedCount} intervals for {resolution} resolution (received {inputValues.Count}).",
                nameof(inputValues));
        }

        // Step 1: Expand to quarter-hourly raw MW values
        var rawQuarterMw = new decimal[window.QuarterCount];
        if (resolution == CurveResolution.PT15M)
        {
            for (int i = 0; i < window.QuarterCount; i++)
            {
                rawQuarterMw[i] = ConvertSingleIntervalToMw(inputValues[i], unit, CurveResolution.PT15M, i + 1);
            }
        }
        else
        {
            for (int h = 0; h < window.HourCount; h++)
            {
                decimal mw = ConvertSingleIntervalToMw(inputValues[h], unit, CurveResolution.PT60M, h + 1);
                for (int q = 0; q < 4; q++)
                {
                    rawQuarterMw[h * 4 + q] = mw;
                }
            }
        }

        // Step 2: Round to 0.1 MW precision
        var points = new List<NormalizedQuarterValue>(window.QuarterCount);
        decimal residualMw = 0m;

        for (int i = 0; i < window.QuarterCount; i++)
        {
            decimal raw = rawQuarterMw[i];
            decimal nominated;

            if (roundingStrategy == RoundingStrategy.CumulativeEnergyPreserving)
            {
                decimal adjusted = Math.Max(0m, raw + residualMw);
                nominated = Math.Round(adjusted, 1, MidpointRounding.AwayFromZero);
                residualMw = adjusted - nominated;
            }
            else
            {
                nominated = Math.Round(raw, 1, MidpointRounding.AwayFromZero);
            }

            points.Add(new NormalizedQuarterValue(i + 1, Math.Round(raw, 4), nominated));
        }

        decimal rawTotalMwh = Math.Round(rawQuarterMw.Sum() * 0.25m, 4);
        decimal nominatedTotalMwh = Math.Round(points.Sum(p => p.NominatedMw) * 0.25m, 4);
        decimal peakMw = points.Count > 0 ? points.Max(p => p.NominatedMw) : 0m;

        return new NormalizedCurveResult(deliveryDate, points, rawTotalMwh, nominatedTotalMwh, peakMw);
    }

    private static decimal ConvertSingleIntervalToMw(
        decimal value,
        PowerUnit unit,
        CurveResolution resolution,
        int position)
    {
        if (value < 0m)
        {
            throw new ArgumentException(
                $"Offtake purchase volume at position {position} cannot be negative ({value} {unit}).");
        }

        return (unit, resolution) switch
        {
            (PowerUnit.MW, _) => value,
            (PowerUnit.KW, _) => value / 1000m,
            (PowerUnit.MWh, CurveResolution.PT15M) => value * 4m,
            (PowerUnit.MWh, CurveResolution.PT60M) => value,
            (PowerUnit.KWh, CurveResolution.PT15M) => (value / 1000m) * 4m,
            (PowerUnit.KWh, CurveResolution.PT60M) => value / 1000m,
            _ => throw new ArgumentOutOfRangeException(nameof(unit))
        };
    }

    public static bool HasValidTenthMwPrecision(decimal mw) =>
        mw >= 0m && mw == Math.Round(mw, 1, MidpointRounding.AwayFromZero);
}
