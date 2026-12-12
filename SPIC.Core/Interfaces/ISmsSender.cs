namespace SPIC.Core.Interfaces;

/// <summary>
/// Sends the farmer portal's one-time sign-in codes. Chosen by Sms:Provider ("Log" | "Msg91",
/// default "Log"); implementations live in Spic.Infrastructure/Services/Sms. An implementation
/// never logs the code except <c>LogSmsSender</c>, which exists for development only.
/// </summary>
public interface ISmsSender
{
    /// <summary>"Log" or "Msg91".</summary>
    string ProviderName { get; }

    /// <summary>True when the provider really delivers SMS (false for the development log sender).</summary>
    bool DeliversRealSms { get; }

    /// <summary>Sends <paramref name="code"/> to the 10-digit Indian mobile <paramref name="phone"/>.</summary>
    Task<SmsSendResult> SendOtpAsync(string phone, string code, CancellationToken ct = default);

    /// <summary>General (non-OTP) text. templateId is the provider's approved template; variables fill it.</summary>
    Task<SmsSendResult> SendTextAsync(string phone, string text, string? templateId, IReadOnlyDictionary<string, string>? variables, CancellationToken ct = default);
}

public sealed record SmsSendResult(bool Success, string? Error = null, string? ProviderGeneratedCode = null)
{
    public static SmsSendResult Ok { get; } = new(true);

    /// <summary>Fixed refusals of a general text: retrying cannot help, so the notification channel marks them permanent.</summary>
    public const string NoTemplateError = "MSG91 needs an approved template id";
    public const string OtpOnlyError = "The APM gateway sends OTP only";

    /// <summary>For a provider that generates its own code instead of accepting one (the APM
    /// gateway): the code it actually sent, so the caller can hash/store THAT value instead of
    /// its own. Every other provider leaves this null and behaves exactly as before.</summary>
    public static SmsSendResult WithProviderCode(string code) => new(true, ProviderGeneratedCode: code);
}
