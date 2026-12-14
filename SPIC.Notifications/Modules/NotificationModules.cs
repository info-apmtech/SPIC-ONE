using Microsoft.Extensions.Options;

namespace SPIC.Notifications.Modules;

/// <summary>The module names that have a switch under <c>Notifications:Modules:&lt;Name&gt;</c>.</summary>
public static class NotificationModules
{
    public const string GuestHouse = "GuestHouse", Welfare = "Welfare", Compliance = "Compliance",
        ContactUs = "ContactUs", StockReconciliation = "StockReconciliation", FarmerOtp = "FarmerOtp", Ifms = "Ifms";
}

/// <summary>True when a module sends through the notification library instead of its own old sender.</summary>
public interface INotificationModuleSwitch
{
    bool IsOn(string module);
}

/// <summary>Reads <see cref="NotificationOptions.Modules"/> on every call, so a changed value is seen at once. Missing, unknown or not-true is off.</summary>
public sealed class NotificationModuleSwitch(IOptionsMonitor<NotificationOptions> options) : INotificationModuleSwitch
{
    public bool IsOn(string module)
    {
        if (string.IsNullOrWhiteSpace(module)) return false;
        var modules = options.CurrentValue.Modules;
        if (modules == null) return false;
        // Compared here, not by the dictionary: configuration binding may have replaced it with a case-sensitive one.
        foreach (var (key, value) in modules)
            if (string.Equals(key, module.Trim(), StringComparison.OrdinalIgnoreCase)) return value;
        return false;
    }
}
