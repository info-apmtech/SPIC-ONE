namespace SPIC.Notifications.Recipients;

public static class PhoneNumbers
{
    private const int LocalDigits = 10;

    /// <summary>
    /// Digits only, country code first and no '+': "9876543210", "+91 98765 43210" and "09876543210" all give "919876543210".
    /// Null when the number is not 10 local digits once a leading 0 or the country code is removed.
    /// </summary>
    public static string? Normalize(string? raw, string defaultCountryCode = "91")
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var digits = new string(raw.Where(char.IsAsciiDigit).ToArray());
        var cc = new string((defaultCountryCode ?? "").Where(char.IsAsciiDigit).ToArray());

        if (digits.Length == LocalDigits) return cc + digits;
        if (digits.Length == LocalDigits + 1 && digits[0] == '0') return cc + digits[1..];
        if (cc.Length > 0 && digits.Length == cc.Length + LocalDigits && digits.StartsWith(cc, StringComparison.Ordinal)) return digits;
        return null;
    }

    /// <summary>Everything but the last four digits hidden: "919876543210" gives "********3210".</summary>
    public static string Mask(string normalized)
    {
        if (string.IsNullOrEmpty(normalized)) return "";
        if (normalized.Length <= 4) return new string('*', normalized.Length);
        return new string('*', normalized.Length - 4) + normalized[^4..];
    }
}
