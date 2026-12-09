namespace Spic.Infrastructure.Services.Sms;

/// <summary>
/// "Sms" configuration section. Provider = "Log" (default, development: the code is written to the
/// API log), "Msg91", or "ApmGateway" (the shared APM SMS relay at sms.apmtechnologies.in, already
/// used in production by other APM products). Every credential here is a secret: supply as
/// environment variables (Key Vault in Azure / Plesk env vars in Preview), never in appsettings.json.
/// </summary>
public sealed class SmsOptions
{
    public const string SectionName = "Sms";
    public const string LogProvider = "Log";
    public const string Msg91Provider = "Msg91";
    public const string ApmGatewayProvider = "ApmGateway";

    public string? Provider { get; set; }
    public Msg91Options Msg91 { get; set; } = new();
    public ApmGatewayOptions ApmGateway { get; set; } = new();

    /// <summary>The configured provider, "Log" when empty or unknown.</summary>
    public string EffectiveProvider => Provider?.Trim() switch
    {
        var p when string.Equals(p, Msg91Provider, StringComparison.OrdinalIgnoreCase) => Msg91Provider,
        var p when string.Equals(p, ApmGatewayProvider, StringComparison.OrdinalIgnoreCase) => ApmGatewayProvider,
        _ => LogProvider
    };
}

public sealed class Msg91Options
{
    public string? AuthKey { get; set; }
    /// <summary>The DLT-approved flow template; its OTP variable must be named "otp" (##otp##).</summary>
    public string? TemplateId { get; set; }
    /// <summary>Optional 6-letter DLT sender id; the template's own sender is used when empty.</summary>
    public string? SenderId { get; set; }
}

/// <summary>The shared APM SMS relay (sms.apmtechnologies.in), already used by other APM products
/// (iLocate, Drone/GreenStar) with their own ApiKey per app. It generates and delivers the OTP
/// itself and returns it in the response body - see ApmGatewaySmsSender's own doc comment.</summary>
public sealed class ApmGatewayOptions
{
    /// <summary>e.g. https://sms.apmtechnologies.in (no trailing slash).</summary>
    public string? BaseUrl { get; set; }
    /// <summary>The app-specific client identifier the gateway was told to recognise for SPIC.</summary>
    public string? ApiKey { get; set; }
}
