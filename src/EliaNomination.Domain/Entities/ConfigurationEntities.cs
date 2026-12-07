using EliaNomination.Domain.Enums;
using EliaNomination.Domain.ValueObjects;

namespace EliaNomination.Domain.Entities;

public sealed class BrpSettings
{
    public int Id { get; set; } = 1;
    public string BrpName { get; set; } = "Belgian Energy Buyer BRP";
    public string BrpEic { get; set; } = "22XBELGIUMBUYERQ"; // Validated/seeded at startup
    public string ControlAreaEic { get; set; } = EicCode.EliaControlArea;
    public string EliaReceiverEic { get; set; } = EicCode.EliaTsoParty;

    public SubmissionMode SubmissionMode { get; set; } = SubmissionMode.AutoSubmitWithSafetyChecks;
    public RoundingStrategy DefaultRoundingStrategy { get; set; } = RoundingStrategy.CumulativeEnergyPreserving;

    /// <summary>Local Brussels Day-Ahead gate closure time (default 14:30 CET/CEST on D-1).</summary>
    public TimeOnly DayAheadGateTimeLocal { get; set; } = new(14, 30);

    /// <summary>Minutes prior to Day-Ahead gate closure when auto-submit executes (e.g. 45 mins -> 13:45 CET).</summary>
    public int AutoSubmitMinutesBeforeGate { get; set; } = 45;

    /// <summary>Minutes prior to delivery quarter start when intraday modification freezes.</summary>
    public int IntradayFreezeLeadMinutes { get; set; } = 60;

    /// <summary>Maximum allowed daily MWh change vs previous revision/day before flagging a safety warning.</summary>
    public decimal MaxSafetyDeltaPercent { get; set; } = 35.0m;

    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AccessPoint
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Ean18Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public GridConnectionType ConnectionType { get; set; } = GridConnectionType.DirectElia;
    public string? DsoName { get; set; }
    public decimal MinExpectedMw { get; set; } = 0.0m;
    public decimal MaxExpectedMw { get; set; } = 250.0m;
    public bool IsDefault { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}
