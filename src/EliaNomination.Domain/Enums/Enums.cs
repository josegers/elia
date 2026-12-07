namespace EliaNomination.Domain.Enums;

public enum ScheduleStatus
{
    Draft = 0,
    Validated = 1,
    Approved = 2,
    Submitting = 3,
    SubmittedAwaitingAck = 4,
    Accepted = 5,
    Confirmed = 6,
    RejectedNack = 7,
    TransmissionError = 8
}

public enum NominationTimeframe
{
    DayAhead = 0,
    Intraday = 1
}

public enum SubmissionMode
{
    AutoSubmitWithSafetyChecks = 0,
    ManualApprovalRequired = 1,
    ImmediateAutoSubmit = 2
}

public enum PowerUnit
{
    MW = 0,
    MWh = 1,
    KW = 2,
    KWh = 3
}

public enum CurveResolution
{
    PT15M = 15,
    PT60M = 60
}

public enum RoundingStrategy
{
    MidpointAwayFromZero = 0,
    CumulativeEnergyPreserving = 1
}

public enum GridConnectionType
{
    DirectElia = 0,
    DsoGlobal = 1
}

public enum AlertSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

public enum B2BEnvironment
{
    Mock = 0,
    Acceptance = 1,
    Production = 2
}
