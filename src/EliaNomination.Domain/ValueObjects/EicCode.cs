namespace EliaNomination.Domain.ValueObjects;

/// <summary>
/// ENTSO-E 16-character Energy Identification Code (EIC) with official check-character verification.
/// Examples: Elia Belgium Control Area = 10YBE----------2, Elia TSO Party = 10X1001A1001A094.
/// </summary>
public sealed record EicCode
{
    public const string EliaControlArea = "10YBE----------2";
    public const string EliaTsoParty = "10X1001A1001A094";

    public string Value { get; }

    private EicCode(string value) => Value = value;

    public static EicCode Parse(string? raw)
    {
        if (!TryParse(raw, out var code, out var error))
        {
            throw new ArgumentException(error, nameof(raw));
        }
        return code!;
    }

    public static bool TryParse(string? raw, out EicCode? result, out string error)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "EIC code cannot be empty.";
            return false;
        }

        var normalized = raw.Trim().ToUpperInvariant();
        if (normalized.Length != 16)
        {
            error = $"EIC code must be exactly 16 characters (got {normalized.Length}).";
            return false;
        }

        for (int i = 0; i < 16; i++)
        {
            if (CharToValue(normalized[i]) < 0)
            {
                error = $"Invalid character '{normalized[i]}' at position {i + 1} in EIC code.";
                return false;
            }
        }

        char expectedCheck = ComputeCheckCharacter(normalized.AsSpan(0, 15));
        if (normalized[15] != expectedCheck)
        {
            error = $"Invalid EIC check character: expected '{expectedCheck}', found '{normalized[15]}'.";
            return false;
        }

        error = string.Empty;
        result = new EicCode(normalized);
        return true;
    }

    public static EicCode CreateFromPrefix15(string prefix15)
    {
        if (string.IsNullOrWhiteSpace(prefix15) || prefix15.Trim().Length != 15)
        {
            throw new ArgumentException("EIC prefix must be exactly 15 characters.", nameof(prefix15));
        }

        var upper = prefix15.Trim().ToUpperInvariant();
        char check = ComputeCheckCharacter(upper);
        if (check == '-')
        {
            throw new ArgumentException("EIC prefix produces '-' as check character, which is disallowed by ENTSO-E.", nameof(prefix15));
        }

        return Parse(upper + check);
    }

    public static char ComputeCheckCharacter(ReadOnlySpan<char> first15)
    {
        if (first15.Length != 15)
        {
            throw new ArgumentException("Prefix must be 15 characters.", nameof(first15));
        }

        int sum = 0;
        for (int i = 0; i < 15; i++)
        {
            int val = CharToValue(first15[i]);
            if (val < 0)
            {
                throw new ArgumentException($"Invalid EIC character '{first15[i]}'.", nameof(first15));
            }
            sum += val * (16 - i);
        }

        int checkVal = 36 - ((sum - 1) % 37);
        return ValueToChar(checkVal);
    }

    private static int CharToValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'A' and <= 'Z' => c - 'A' + 10,
        '-' => 36,
        _ => -1
    };

    private static char ValueToChar(int v) => v switch
    {
        >= 0 and <= 9 => (char)('0' + v),
        >= 10 and <= 35 => (char)('A' + (v - 10)),
        36 => '-',
        _ => throw new ArgumentOutOfRangeException(nameof(v))
    };

    public override string ToString() => Value;
}
