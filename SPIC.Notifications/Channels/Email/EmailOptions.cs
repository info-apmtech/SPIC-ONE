namespace SPIC.Notifications.Channels.Email;

/// <summary>SMTP settings, bound to the existing "Alerts:Email" section. Property names match ContactUsMailOptions.</summary>
public sealed class EmailOptions
{
    public const string SectionName = "Alerts:Email";

    public string Host { get; set; } = string.Empty;
    public int Port { get; set; } = 587;
    public bool UseStartTls { get; set; } = true;
    public string UserName { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string FromAddress { get; set; } = string.Empty;
    public string FromName { get; set; } = "SPIC";
}
