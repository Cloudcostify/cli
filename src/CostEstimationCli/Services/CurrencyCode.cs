using System.Globalization;
using System.Text.RegularExpressions;

namespace CostEstimationCli.Services;

/// <summary>
/// Helpers for the optional pricing currency: validation, the <c>--currency</c> option, the request URL
/// and amount formatting. USD keeps the existing dollar format; other currencies are shown with their code.
/// </summary>
public static partial class CurrencyCode
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>Returns the upper-case ISO-4217 code, or null for null/blank. Throws for anything else.</summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (!Iso4217().IsMatch(trimmed))
        {
            throw new ArgumentException("Currency must be a three-letter ISO-4217 code.");
        }

        return trimmed.ToUpperInvariant();
    }

    /// <summary>Reads <c>--currency &lt;code&gt;</c> from the arguments. Returns null when absent.</summary>
    public static string? FromArgs(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--currency")
            {
                if (i + 1 >= args.Length)
                {
                    throw new ArgumentException("--currency needs a value.");
                }

                return Normalize(args[i + 1]);
            }
        }

        return null;
    }

    /// <summary>Adds <c>currency=&lt;code&gt;</c> to a URL's query string, or returns the URL unchanged when none.</summary>
    public static string WithCurrency(string url, string? currency)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (currency is null)
        {
            return url;
        }

        var separator = url.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{url}{separator}currency={Uri.EscapeDataString(currency)}";
    }

    /// <summary>Formats an amount: <c>$1,234.56</c> for USD or an unknown currency, <c>1,234.56 DKK</c> otherwise.</summary>
    public static string Format(decimal amount, string? currency)
    {
        var number = amount.ToString("N2", Invariant);
        return string.IsNullOrWhiteSpace(currency) || string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase)
            ? $"${number}"
            : $"{number} {currency.ToUpperInvariant()}";
    }

    [GeneratedRegex("^[A-Za-z]{3}$", RegexOptions.CultureInvariant)]
    private static partial Regex Iso4217();
}
