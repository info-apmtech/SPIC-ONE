namespace Spic.Infrastructure.Services.Sms;

/// <summary>The one place a phone number is masked for SMS logs: everything but the last four digits.</summary>
internal static class SmsPhoneMask
{
    public static string LastFour(string? phone) =>
        string.IsNullOrEmpty(phone) ? "(none)" : phone.Length <= 4 ? new string('x', phone.Length) : new string('x', phone.Length - 4) + phone[^4..];
}
