using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SPIC.Notifications.Modules;

/// <summary>The module names that have a switch under <c>Notifications:Modules:&lt;Name&gt;</c>.</summary>
public static class NotificationModules
{
    public const string GuestHouse = "GuestHouse", Welfare = "Welfare", Compliance = "Compliance",
        ContactUs = "ContactUs", StockReconciliation = "StockReconciliation", FarmerOtp = "FarmerOtp", Ifms = "Ifms",
        PannaiSeithi = "PannaiSeithi";
}

/// <summary>True when a module sends through the notification library instead of its own old sender.</summary>
public interface INotificationModuleSwitch
{
    bool IsOn(string module);
}

/// <summary>
/// Reads <see cref="NotificationOptions.Modules"/> on every call, so a changed value is seen at once. Missing, unknown or
/// not-true is off. A <c>Notifications</c> section that cannot be read (a malformed value such as
/// <c>Notifications__PollSeconds=abc</c> makes the binder throw) is also off, so every module keeps its old sender; one
/// warning with the exception type only is logged (the switch is a singleton, so once per process).
/// </summary>
public sealed class NotificationModuleSwitch(IOptionsMonitor<NotificationOptions> options, ILogger<NotificationModuleSwitch>? log = null) : INotificationModuleSwitch
{
    private int _warned;

    public bool IsOn(string module)
    {
        if (string.IsNullOrWhiteSpace(module)) return false;
        Dictionary<string, bool>? modules;
        try
        {
            modules = options.CurrentValue.Modules;
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _warned, 1) == 0)
                log?.LogWarning("The Notifications settings could not be read ({ExceptionType}); every module switch is treated as off.", ex.GetType().Name);
            return false;
        }
        if (modules == null) return false;
        // Compared here, not by the dictionary: configuration binding may have replaced it with a case-sensitive one.
        foreach (var (key, value) in modules)
            if (string.Equals(key, module.Trim(), StringComparison.OrdinalIgnoreCase)) return value;
        return false;
    }
}
