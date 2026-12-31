using Microsoft.Win32;
using ThinkJetGpib.Printer;

namespace ThinkJetGpib.Bridge;

/// <summary>The bridge as it runs on a PC: printing over NI-VISA, with this Windows' port settings.</summary>
public static class WindowsBridge
{
    public static BridgeServer Create(BridgeConfig config) => new(config,
        abandon => new VisaPrinterSink(config.Resource, config.TimeoutMs, abandon),
        () => ClearPrinter(config),
        PortMonitorPatience());

    /// <summary>
    /// Device Clear, or for a printer in Listen Always, which isn't addressed, a reset sent as data.
    /// A Device Clear to the whole bus would reach it too, but would also reset every instrument. The
    /// reset waits until the printer takes it (paper loaded): without it, the next job would start in
    /// the middle of this one. The print thread is a background thread, so this can't hold up a stop.
    /// </summary>
    private static void ClearPrinter(BridgeConfig config)
    {
        if (config.ListenOnly)
        {
            using var reset = new VisaPrinterSink(config.Resource, config.TimeoutMs, () => false);
            reset.Write(ThinkJet.ResetAfterPartialJob, last: true);
            return;
        }
        using var clear = new VisaPrinterSink(config.Resource, 5000);
        clear.DeviceClear();
    }

    /// <summary>How long the port monitor waits for a sent job: its TcpAckTimeout, in seconds.</summary>
    private static TimeSpan PortMonitorPatience()
    {
        try
        {
            using RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using RegistryKey? ports = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Print\Monitors\Standard TCP/IP Port\Ports");
            if (ports?.GetValue("TcpAckTimeout") is int seconds and > 0) return TimeSpan.FromSeconds(seconds);
        }
        catch (Exception) { /* the default will do */ }
        return JobReceiver.DefaultPatience;
    }
}
