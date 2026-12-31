using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Microsoft.Win32;
using ThinkJetGpib.Bridge;
using ThinkJetGpib.Driver;

namespace ThinkJetGpib.Setup;

/// <summary>
/// Configures Windows for the printer, and removes that again. Inno Setup (packaging/ThinkJetGpib.iss)
/// installs this exe and runs --configure, then --unconfigure when uninstalling. The exe carries the
/// driver files and the two PowerShell scripts as embedded resources: it extracts them next to itself
/// and runs them in 64-bit PowerShell. It is also the service binary.
/// </summary>
public sealed class Installer(SetupOptions options)
{
    public const string ProductName = "ThinkJet GPIB Printer (HP 2225)";
    /// <summary>Settings > Apps entry the pre-Inno installer (1.0.0 and earlier builds) wrote itself.</summary>
    private const string LegacyArpKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\ThinkJetGpib";

    private static string InstalledExe => Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the program's own exe.");
    private static string InstallDir => Path.GetDirectoryName(InstalledExe)!;
    private static string StateFile => Path.Combine(BridgeConfig.DataDir, "install-state.json");
    private static string Version =>
        typeof(Installer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "0.0.0";

    public int Configure()
    {
        Banner($"{ProductName} {Version}: configuring Windows");

        if (RuntimeInformation.OSArchitecture != Architecture.X64)
            return Fail($"This driver is for 64-bit (x64) Windows; this PC is {RuntimeInformation.OSArchitecture}.");

        if (!Visa.IsAvailable())
            return Fail("NI-VISA was not found (visa32.dll). Install NI-VISA and NI-488.2, then run setup again.");
        Say("NI-VISA found.");

        var existing = BridgeConfig.Load(BridgeConfig.DefaultPath);
        var config = existing;
        config.Resource = ChooseResource(existing.Resource);
        config.ListenOnly = options.ListenOnly
            ?? (options.Quiet ? existing.ListenOnly : AskYesNo("Is the printer's Listen Always (listen only) switch on?", existing.ListenOnly));
        if (options.Port is int port) config.Port = port;

        CheckResource(config.Resource);

        bool testPage = options.TestPage ?? (!options.Quiet && AskYesNo("Print a Windows test page when setup finishes?", true));

        try
        {
            if (File.Exists(StateFile) || ServiceExists())
            {
                Banner("Removing the previous configuration");
                RunUninstallScript();
            }
            RemoveLegacyArpEntry();

            Banner("Writing settings");
            ExtractPayload(InstallDir);
            WriteFontDll(Path.Combine(InstallDir, "driver"));
            config.Save(BridgeConfig.DefaultPath);
            Say($"Settings: {BridgeConfig.DefaultPath} ({config.Resource}, port {config.Port})");

            Banner("Installing driver, printer and service");
            RunScript(Path.Combine(InstallDir, "scripts", "install.ps1"),
                $"-InstallDir {Quote(InstallDir)} -ExePath {Quote(InstalledExe)} -StateFile {Quote(StateFile)} " +
                $"-Port {config.Port}" + (testPage ? " -TestPage" : ""));
        }
        catch (Exception ex)
        {
            return Fail(ex.Message + Environment.NewLine +
                        "Fix the cause and run setup again (it cleans up the partial install first).");
        }

        Banner("Configured");
        Say("Printer:  HP 2225 ThinkJet");
        Say($"Resource: {config.Resource}{(config.ListenOnly ? " (printer in listen only)" : "")}");
        Say("Service:  ThinkJet GPIB Print Bridge");
        Say($"Log:      {Log.FilePath}");
        Pause();
        return 0;
    }

    /// <summary>Removes what <see cref="Configure"/> set up, and the settings and logs. The install
    /// folder is the uninstaller's to remove.</summary>
    public int Unconfigure()
    {
        Banner($"Removing {ProductName}");
        try
        {
            RunUninstallScript();
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }

        RemoveLegacyArpEntry();
        foreach (string file in new[] { BridgeConfig.DefaultPath, Log.FilePath, Path.Combine(BridgeConfig.DataDir, "bridge.1.log"),
                                        Path.Combine(BridgeConfig.DataDir, "setup.log") })
            try { File.Delete(file); } catch (Exception) { }
        try { Directory.Delete(BridgeConfig.DataDir); } catch (Exception) { }

        Banner("Removed");
        Pause();
        return 0;
    }

    private static void RemoveLegacyArpEntry()
    {
        try { Registry.LocalMachine.DeleteSubKeyTree(LegacyArpKey, throwOnMissingSubKey: false); } catch (Exception) { }
    }

    /// <summary>Runs uninstall.ps1 from a fresh copy of the payload in %TEMP%, so it neither
    /// depends on nor locks the install folder.</summary>
    private static void RunUninstallScript()
    {
        string temp = Path.Combine(Path.GetTempPath(), "ThinkJetGpib-setup-" + Environment.ProcessId);
        try
        {
            ExtractPayload(temp);
            RunScript(Path.Combine(temp, "scripts", "uninstall.ps1"), $"-StateFile {Quote(StateFile)}");
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    // ---- Address ---------------------------------------------------------------------------------

    private string ChooseResource(string current)
    {
        if (options.Resource is not null) return options.Resource;
        int fallback = BridgeConfig.AddressOf(current) ?? 5;
        // Keep the board (GPIB1::...) of the current setting; only the address is asked for.
        string board = BridgeConfig.AddressOf(current) is not null ? current.Split("::")[0] : "GPIB0";
        if (options.Address is int a)
            return a is >= 0 and <= 30 ? $"{board}::{a}::INSTR" : throw new ArgumentException($"--address {a} is not a primary address from 0 to 30.");
        if (options.Quiet) return $"{board}::{fallback}::INSTR";

        while (true)
        {
            Console.Write($"GPIB address of the HP 2225 [{fallback}]: ");
            string? text = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(text)) return $"{board}::{fallback}::INSTR";
            if (int.TryParse(text, out int n) && n is >= 0 and <= 30) return $"{board}::{n}::INSTR";
            Console.WriteLine("  Enter a primary address from 0 to 30.");
        }
    }

    private static void CheckResource(string resource)
    {
        try
        {
            using var sink = new VisaPrinterSink(resource, 3000);
            Say($"Opened {resource}.");
        }
        catch (Exception ex)
        {
            Warn($"Could not open {resource}: {ex.Message}");
            Warn("Setup carries on. Jobs wait in the queue until the GPIB interface and the printer are reachable.");
        }
    }

    // ---- Payload and scripts -------------------------------------------------------------------

    /// <summary>Writes the embedded driver/ and scripts/ files under <paramref name="root"/>.</summary>
    private static string ExtractPayload(string root)
    {
        Assembly asm = typeof(Installer).Assembly;
        foreach (string name in asm.GetManifestResourceNames())
        {
            if (!name.StartsWith("payload/", StringComparison.Ordinal)) continue;
            string relative = name["payload/".Length..].Replace('/', Path.DirectorySeparatorChar);
            string target = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using Stream source = asm.GetManifestResourceStream(name)!;
            using FileStream output = File.Create(target);
            source.CopyTo(output);
        }
        return root;
    }

    /// <summary>The driver's font DLL. A release build carries it in the payload, generated and
    /// Authenticode-signed at build time (packaging\Build-Installer.ps1): Smart App Control and other
    /// application control policies block an unsigned DLL, and then nothing prints (CreateDC fails
    /// with error 4551). A build without one generates it here (see <see cref="FontMetrics"/>).</summary>
    private static void WriteFontDll(string driverDir)
    {
        string path = Path.Combine(driverDir, FontMetrics.DllName);
        if (typeof(Installer).Assembly.GetManifestResourceInfo("payload/driver/" + FontMetrics.DllName) is not null)
        {
            if (!File.Exists(path)) throw new InvalidOperationException($"The payload's {FontMetrics.DllName} was not extracted to {driverDir}.");
            return;
        }
        File.WriteAllBytes(path, FontMetrics.BuildResourceDll());
    }

    /// <summary>Writes the complete driver package (INF, GPD and font DLL) to <paramref name="dir"/>.</summary>
    public static void WriteDriverFiles(string dir)
    {
        string temp = Path.Combine(Path.GetTempPath(), "ThinkJetGpib-export-" + Environment.ProcessId);
        try
        {
            ExtractPayload(temp);
            Directory.CreateDirectory(dir);
            foreach (string file in Directory.GetFiles(Path.Combine(temp, "driver")))
                File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), overwrite: true);
            WriteFontDll(dir);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch (Exception) { }
        }
    }

    /// <summary>Runs a script in 64-bit Windows PowerShell (this process is 32-bit, so go through
    /// Sysnative) and shows its output. Throws if the script fails.</summary>
    private static string PowerShellPath()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string sysnative = Path.Combine(windows, "Sysnative", @"WindowsPowerShell\v1.0\powershell.exe");
        return File.Exists(sysnative) ? sysnative : Path.Combine(windows, "System32", @"WindowsPowerShell\v1.0\powershell.exe");
    }

    /// <summary>
    /// Started from PowerShell 7, setup inherits a PSModulePath that puts PowerShell 7's modules
    /// first, and Windows PowerShell 5.1 then fails to load those (e.g. Microsoft.PowerShell.Security
    /// for New-FileCatalog). With the variable removed, 5.1 builds its own default module path.
    /// </summary>
    private static void UseDefaultModulePath(ProcessStartInfo psi) => psi.Environment.Remove("PSModulePath");

    private static void RunScript(string script, string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = PowerShellPath(),
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File {Quote(script)} {arguments}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        UseDefaultModulePath(psi);
        using Process process = Process.Start(psi)!;
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) Console.WriteLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) WriteColor(e.Data, ConsoleColor.Red); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(script)} failed (exit code {process.ExitCode}); see the messages above.");
    }

    private static bool ServiceExists() =>
        ServiceController.GetServices().Any(s => s.ServiceName.Equals(BridgeService.Name, StringComparison.OrdinalIgnoreCase));

    // ---- Console helpers -----------------------------------------------------------------------

    private static string Quote(string s) => "\"" + s.TrimEnd('\\') + "\"";

    private bool AskYesNo(string question, bool defaultYes)
    {
        Console.Write($"{question} [{(defaultYes ? "Y/n" : "y/N")}]: ");
        string? answer = Console.ReadLine()?.Trim();
        return string.IsNullOrEmpty(answer) ? defaultYes : answer.StartsWith('y') || answer.StartsWith('Y');
    }

    private void Pause()
    {
        if (options.Quiet) return;
        Console.WriteLine();
        Console.Write("Press Enter to close.");
        Console.ReadLine();
    }

    private int Fail(string message)
    {
        Console.WriteLine();
        WriteColor("Setup failed: " + message, ConsoleColor.Red);
        Pause();
        return 1;
    }

    private static void Banner(string text)
    {
        Console.WriteLine();
        WriteColor(text, ConsoleColor.Cyan);
    }

    private static void Say(string text) => Console.WriteLine("  " + text);
    // Setup shows lines starting "Warning:" on its last page.
    private static void Warn(string text) => WriteColor("Warning: " + text, ConsoleColor.Yellow);

    private static void WriteColor(string text, ConsoleColor color)
    {
        ConsoleColor before = Console.ForegroundColor;
        Console.ForegroundColor = color;
        Console.WriteLine(text);
        Console.ForegroundColor = before;
    }
}

public sealed record SetupOptions
{
    public int? Address { get; init; }
    public string? Resource { get; init; }
    /// <summary>Null keeps the current setting, or asks.</summary>
    public bool? ListenOnly { get; init; }
    public int? Port { get; init; }
    public bool? TestPage { get; init; }
    public bool Quiet { get; init; }
}
