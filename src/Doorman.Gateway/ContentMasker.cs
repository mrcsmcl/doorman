namespace Doorman.Gateway;

using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Doorman.Core;

/// <summary>
/// Finds CPF, CNPJ, e-mail and Brazilian phone values by their content, whatever the column name.
/// Digits become '*' and punctuation stays (shape kept); an e-mail becomes "***@***".
/// </summary>
/// <remarks>
/// CPF/CNPJ need valid check digits (formatted or digits only, never all-equal digits). Phones need a
/// formatting signal: "+55", a parenthesized area code, "DD 9XXXX-XXXX" or "9XXXX-XXXX"; a bare run of
/// digits is never a phone. Text cells are scanned for embedded matches; integral numeric cells are checked
/// as a whole, padded with leading zeros (CPF from 9 digits, CNPJ from 12) because the zeros were lost.
/// Scanning uses source-generated regexes over spans and allocates only when something is masked.
/// </remarks>
internal static partial class ContentMasker
{
    private const string EmailMask = "***@***";
    private const string Boundary = @"(?<![\p{L}\d_])";

    /// <summary>Returns the masked text, or null when nothing in <paramref name="text"/> is sensitive.</summary>
    public static string? MaskText(string text, SensitiveValueKind kinds)
    {
        if (kinds == SensitiveValueKind.None || text.Length < 7)
        {
            return null;
        }

        var span = text.AsSpan();
        var hasDigit = span.IndexOfAnyInRange('0', '9') >= 0;
        var hasAt = span.IndexOf('@') >= 0;
        List<(int Start, int Length, bool Email)>? hits = null;

        if (hasDigit)
        {
            if (kinds.HasFlag(SensitiveValueKind.Cpf))
            {
                foreach (var match in CpfPattern().EnumerateMatches(span))
                {
                    if (IsValidCpf(span.Slice(match.Index, match.Length)))
                    {
                        (hits ??= []).Add((match.Index, match.Length, false));
                    }
                }
            }

            if (kinds.HasFlag(SensitiveValueKind.Cnpj))
            {
                foreach (var match in CnpjPattern().EnumerateMatches(span))
                {
                    if (IsValidCnpj(span.Slice(match.Index, match.Length)))
                    {
                        (hits ??= []).Add((match.Index, match.Length, false));
                    }
                }
            }

            if (kinds.HasFlag(SensitiveValueKind.Phone))
            {
                foreach (var match in PhonePattern().EnumerateMatches(span))
                {
                    (hits ??= []).Add((match.Index, match.Length, false));
                }
            }
        }

        if (hasAt && kinds.HasFlag(SensitiveValueKind.Email))
        {
            foreach (var match in EmailPattern().EnumerateMatches(span))
            {
                (hits ??= []).Add((match.Index, match.Length, true));
            }
        }

        if (hits is null)
        {
            return null;
        }

        hits.Sort((a, b) => a.Start.CompareTo(b.Start));
        var builder = new StringBuilder(text.Length);
        var position = 0;
        foreach (var (start, length, email) in hits)
        {
            if (start < position)
            {
                continue; // overlaps a match already masked
            }

            builder.Append(span[position..start]);
            if (email)
            {
                builder.Append(EmailMask);
            }
            else
            {
                for (var i = start; i < start + length; i++)
                {
                    builder.Append(char.IsAsciiDigit(text[i]) ? '*' : text[i]);
                }
            }

            position = start + length;
        }

        builder.Append(span[position..]);
        return builder.ToString();
    }

    /// <summary>Returns the replacement for an integral numeric cell that is a CPF/CNPJ, or null.</summary>
    public static string? MaskNumber(object value, SensitiveValueKind kinds)
    {
        if ((kinds & (SensitiveValueKind.Cpf | SensitiveValueKind.Cnpj)) == 0)
        {
            return null;
        }

        BigInteger number;
        switch (value)
        {
            case long l: number = l; break;
            case int i: number = i; break;
            case short s: number = s; break;
            case byte b: number = b; break;
            case ulong ul: number = ul; break;
            case uint ui: number = ui; break;
            case decimal d when decimal.Truncate(d) == d: number = new BigInteger(d); break;
            case BigInteger big: number = big; break;
            default: return null;
        }

        if (number.Sign <= 0 || number > 99_999_999_999_999)
        {
            return null;
        }

        var digits = ((long)number).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Span<char> padded = stackalloc char[14];
        if (kinds.HasFlag(SensitiveValueKind.Cpf) && digits.Length is >= 9 and <= 11)
        {
            var cpf = padded[..11];
            cpf.Fill('0');
            digits.CopyTo(cpf[(11 - digits.Length)..]);
            return IsValidCpf(cpf) ? new string('*', 11) : null;
        }

        if (kinds.HasFlag(SensitiveValueKind.Cnpj) && digits.Length is >= 12 and <= 14)
        {
            padded.Fill('0');
            digits.CopyTo(padded[(14 - digits.Length)..]);
            return IsValidCnpj(padded) ? new string('*', 14) : null;
        }

        return null;
    }

    /// <summary>True for 11 digits (punctuation ignored) with valid check digits and not all equal.</summary>
    internal static bool IsValidCpf(ReadOnlySpan<char> text)
    {
        Span<int> d = stackalloc int[11];
        if (!TryDigits(text, d, 11))
        {
            return false;
        }

        return !AllEqual(d) && d[9] == CheckDigit(d[..9], 10) && d[10] == CheckDigit(d[..10], 11);
    }

    /// <summary>True for 14 digits (punctuation ignored) with valid check digits and not all equal.</summary>
    internal static bool IsValidCnpj(ReadOnlySpan<char> text)
    {
        Span<int> d = stackalloc int[14];
        if (!TryDigits(text, d, 14))
        {
            return false;
        }

        return !AllEqual(d) && d[12] == CnpjDigit(d[..12]) && d[13] == CnpjDigit(d[..13]);
    }

    private static bool TryDigits(ReadOnlySpan<char> text, Span<int> digits, int expected)
    {
        var count = 0;
        foreach (var c in text)
        {
            if (!char.IsAsciiDigit(c))
            {
                continue;
            }

            if (count == expected)
            {
                return false;
            }

            digits[count++] = c - '0';
        }

        return count == expected;
    }

    private static bool AllEqual(ReadOnlySpan<int> d)
    {
        foreach (var x in d)
        {
            if (x != d[0])
            {
                return false;
            }
        }

        return true;
    }

    // CPF: weights run from (length + 1) down to 2.
    private static int CheckDigit(ReadOnlySpan<int> d, int firstWeight)
    {
        var sum = 0;
        for (var i = 0; i < d.Length; i++)
        {
            sum += d[i] * (firstWeight - i);
        }

        var rest = sum % 11;
        return rest < 2 ? 0 : 11 - rest;
    }

    // CNPJ: weights 2..9 repeating from the right.
    private static int CnpjDigit(ReadOnlySpan<int> d)
    {
        var sum = 0;
        var weight = 2;
        for (var i = d.Length - 1; i >= 0; i--)
        {
            sum += d[i] * weight;
            weight = weight == 9 ? 2 : weight + 1;
        }

        var rest = sum % 11;
        return rest < 2 ? 0 : 11 - rest;
    }

    [GeneratedRegex(Boundary + @"(?:\d{3}\.\d{3}\.\d{3}-\d{2}|\d{11})(?!\d)(?![.,]\d)", RegexOptions.CultureInvariant)]
    private static partial Regex CpfPattern();

    [GeneratedRegex(Boundary + @"(?:\d{2}\.\d{3}\.\d{3}/\d{4}-\d{2}|\d{14})(?!\d)(?![.,]\d)", RegexOptions.CultureInvariant)]
    private static partial Regex CnpjPattern();

    [GeneratedRegex(
        @"(?<![\p{L}\d_\-])(?:\+55 ?\(?[1-9][1-9]\)?[ \-]?(?:9\d{4}|[2-5]\d{3})[ \-]?\d{4}" +
        @"|\([1-9][1-9]\) ?(?:9\d{4}|[2-5]\d{3})-?\d{4}" +
        @"|[1-9][1-9] (?:9\d{4}|[2-5]\d{3})-\d{4}" +
        @"|9\d{4}-\d{4})(?!\d)",
        RegexOptions.CultureInvariant)]
    private static partial Regex PhonePattern();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9._%+\-])[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}",
        RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();
}
