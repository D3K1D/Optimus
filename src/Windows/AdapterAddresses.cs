using System.Net.NetworkInformation;

namespace OptimizationTool.Windows;

/// <summary>
/// m9 §21 phase 1: this PC's own network adapters' hardware addresses, which free command output shows (every other
/// device's address is masked). A pure read of the adapter list; anything unreadable gives none, so every address is masked.
/// </summary>
public static class AdapterAddresses
{
    public static IEnumerable<string?> Own()
    {
        try
        {
            return [.. NetworkInterface.GetAllNetworkInterfaces()
                .Select(n => n.GetPhysicalAddress().ToString())
                .Where(a => a.Length == 12)];
        }
        catch (NetworkInformationException ex)
        {
            // Every address is then masked in command output.
            OptimizationTool.Transport.Logging.AppLog.Current.Warn($"command: own adapter addresses unreadable win32={ex.ErrorCode}",
                OptimizationTool.Transport.Logging.ErrorSites.CommandIdentityUnreadable);
            return [];
        }
    }
}
