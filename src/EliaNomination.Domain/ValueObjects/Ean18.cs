namespace EliaNomination.Domain.ValueObjects;

/// <summary>
/// 18-digit GS1 European Article Number (EAN-18) identifying a physical Elia Access Point or DSO Global Access Point.
/// Validates the GS1 Modulo-10 check digit.
/// </summary>
public sealed record Ean18
{
    public string Value { get; }

    private Ean18(string value) => Value = value;

    public static Ean18 Parse(string? raw)
    {
        if (!TryParse(raw, out var ean, out var error))
        {
            throw new ArgumentException(error, nameof(raw));
        }
        return ean!;
    }

    public static bool TryParse(string? raw, out Ean18? result, out string error)
    {
        result = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "EAN-18 code cannot be empty.";
            return false;
        }

        var normalized = raw.Trim();
        if (normalized.Length != 18 || !normalized.All(char.IsAsciiDigit))
        {
            error = "EAN-18 code must consist of exactly 18 digits.";
            return false;
        }

        char expectedCheck = ComputeCheckDigit(normalized.AsSpan(0, 17));
        if (normalized[17] != expectedCheck)
        {
            error = $"Invalid EAN-18 GS1 check digit: expected '{expectedCheck}', found '{normalized[17]}'.";
            return false;
        }

        error = string.Empty;
        result = new Ean18(normalized);
        return true;
    }

    public static Ean18 CreateFromPrefix17(string prefix17)
    {
        if (string.IsNullOrWhiteSpace(prefix17) || prefix17.Trim().Length != 17 || !prefix17.Trim().All(char.IsAsciiDigit))
        {
            throw new ArgumentException("EAN-18 prefix must be 17 digits.", nameof(prefix17));
        }

        var clean = prefix17.Trim();
        return Parse(clean + ComputeCheckDigit(clean));
    }

    public static char ComputeCheckDigit(ReadOnlySpan<char> first17)
    {
        if (first17.Length != 17)
        {
            throw new ArgumentException("EAN-18 prefix must be 17 digits.", nameof(first17));
        }

        int sum = 0;
        for (int i = 0; i < 17; i++)
        {
            int digit = first17[i] - '0';
            if (digit is < 0 or > 9)
            {
                throw new ArgumentException("Invalid digit in EAN-18 prefix.", nameof(first17));
            }
            // Rightmost data digit (index 16) gets weight 3, alternating 3, 1, 3, 1...
            int weight = (i % 2 == 0) ? 3 : 1;
            sum += digit * weight;
        }

        int check = (10 - (sum % 10)) % 10;
        return (char)('0' + check);
    }

    public override string ToString() => Value;
}
