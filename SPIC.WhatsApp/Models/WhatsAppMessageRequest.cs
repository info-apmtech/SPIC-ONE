namespace SPIC.WhatsApp.Models;

/// <summary>A plain text message. Only deliverable inside the 24h customer-service window.</summary>
public sealed class WhatsAppTextMessageRequest
{
    public string To { get; set; } = "";
    public string Body { get; set; } = "";
    public bool PreviewUrl { get; set; }
}

/// <summary>An approved template message (works outside the 24h window).</summary>
public sealed class WhatsAppTemplateMessageRequest
{
    public string To { get; set; } = "";
    public string TemplateName { get; set; } = "";
    public string LanguageCode { get; set; } = "en";

    /// <summary>Positional body parameters ({{1}}, {{2}}, ...) in order.</summary>
    public List<string> BodyParameters { get; set; } = new();
}
