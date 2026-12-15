namespace SPIC.WhatsApp.Models;

/// <summary>Bound from the "WhatsApp" configuration section. Never hardcode these values.</summary>
public sealed class WhatsAppOptions
{
    public const string SectionName = "WhatsApp";
    public const string HttpClientName = "SPIC.WhatsApp";

    /// <summary>Meta Graph API base address. Overridable for tests or proxies.</summary>
    public string BaseUrl { get; set; } = "https://graph.facebook.com";

    /// <summary>Permanent system-user access token. Keep in user-secrets / environment / Key Vault.</summary>
    public string AccessToken { get; set; } = "";

    /// <summary>The WhatsApp Business phone number ID (not the phone number itself).</summary>
    public string PhoneNumberId { get; set; } = "";

    /// <summary>Graph API version, e.g. "v21.0". Configurable, never hardcoded in the code.</summary>
    public string ApiVersion { get; set; } = "";

    /// <summary>Shared secret echoed back during the GET webhook verification handshake.</summary>
    public string WebhookVerifyToken { get; set; } = "";

    /// <summary>
    /// Meta app secret. When set, every POST webhook must carry a valid X-Hub-Signature-256.
    /// When empty, signature validation is skipped (development only).
    /// </summary>
    public string AppSecret { get; set; } = "";

    /// <summary>Country calling code applied to 10-digit national numbers (India = 91).</summary>
    public string DefaultCountryCode { get; set; } = "91";

    /// <summary>Outgoing request timeout in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 15;

    /// <summary>Host environment name (e.g. "Development", "Staging", "Production").</summary>
    public string EnvironmentName { get; set; } = "";

    /// <summary>Must be explicitly set to true to allow outbound sends in non-Production environments (default: false).</summary>
    public bool AllowSendingInNonProduction { get; set; } = false;

    /// <summary>When AllowSendingInNonProduction is true in non-Production, only normalized numbers in this allowlist may receive messages.</summary>
    public List<string> AllowedTestRecipients { get; set; } = new();

    public bool CanSend =>
        !string.IsNullOrWhiteSpace(AccessToken) &&
        !string.IsNullOrWhiteSpace(PhoneNumberId) &&
        !string.IsNullOrWhiteSpace(ApiVersion);
}
