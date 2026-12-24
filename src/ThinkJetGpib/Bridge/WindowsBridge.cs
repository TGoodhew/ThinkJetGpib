using Microsoft.Win32;

namespace ThinkJetGpib.Bridge;

/// <summary>The bridge as it runs on a PC: printing over NI-VISA, with this Windows' port settings.</summary>
public static class WindowsBridge
{
    public static BridgeServer Create(BridgeConfig config) => new(config,
        abandon => new VisaPrinterSink(config.Resource, config.TimeoutMs, abandon),
        () => { using var clear = new VisaPrinterSink(config.Resource, 5000); clear.DeviceClear(); },
        PortMonitorPatience());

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
