using System.ServiceProcess;
using ThinkJetGpib.Bridge;
using ThinkJetGpib.Driver;
using ThinkJetGpib.Setup;

namespace ThinkJetGpib;

/// <summary>
/// ThinkJetGpib.exe is installed by ThinkJetGpib-Setup-&lt;version&gt;.exe (Inno Setup, packaging/), which
/// runs --configure after copying the files and --unconfigure when uninstalling. The modes:
///   --configure [--address N | --resource R] [--listen-only|--no-listen-only] [--port P]
///               [--test-page|--no-test-page] [--quiet]
///                   install the driver, port, printer and bridge service (again: it replaces them)
///   --unconfigure [--quiet]   remove them, the signing certificate and the settings
///   --check                   is NI-VISA there? 0 yes, 3 no (Setup asks before installing)
///   --service                 run as the bridge service (the SCM starts it this way)
///   --console                 run the bridge in this window, for debugging
///   --print-file FILE         send a file to the printer, bypassing Windows (a job captured
///                             from the driver is translated first)
///   --translate IN OUT        write the printer commands for a captured job to a file
///   --density-test            print a page comparing 96 and 192 dpi graphics (bench check)
///   --export-driver DIR       write the driver files (INF, GPD, font DLL) to a folder
/// </summary>
internal static class Program
{
    /// <summary>--check's exit code when NI-VISA is missing.</summary>
    private const int VisaMissing = 3;

    private static int Main(string[] args)
    {
        try
        {
            if (Has(args, "--service"))
            {
                ServiceBase.Run(new BridgeService());
                return 0;
            }
            if (Has(args, "--console")) return RunConsole();
            if (Value(args, "--print-file") is string file) return PrintFile(file);
            if (Values(args, "--translate", 2) is [string inPath, string outPath]) return Translate(inPath, outPath);
            if (Value(args, "--export-driver") is string dir) return ExportDriver(dir);
            if (Has(args, "--density-test")) return Print(new MemoryStream(DensityTest.Build()));
            if (Has(args, "--check")) return Check();
            if (Has(args, "--help") || Has(args, "-h") || Has(args, "/?")) return Usage();

            var options = new SetupOptions
            {
                Address = IntValue(args, "--address"),
                Resource = Value(args, "--resource"),
                ListenOnly = Has(args, "--listen-only") ? true : Has(args, "--no-listen-only") ? false : null,
                Port = IntValue(args, "--port"),
                TestPage = Has(args, "--test-page") ? true : Has(args, "--no-test-page") ? false : null,
                Quiet = Has(args, "--quiet"),
            };
            var installer = new Installer(options);
            if (Has(args, "--configure")) return installer.Configure();
            // --uninstall is what the pre-Inno installer registered in Settings > Apps.
            if (Has(args, "--unconfigure") || Has(args, "--uninstall")) return installer.Unconfigure();
            return Usage();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int Check()
    {
        if (Visa.IsAvailable())
        {
            Console.WriteLine("NI-VISA found.");
            return 0;
        }
        Console.WriteLine("NI-VISA was not found (visa32.dll).");
        return VisaMissing;
    }

    private static int RunConsole()
    {
        Log.EchoToConsole = true;
        var server = WindowsBridge.Create(BridgeConfig.Load(BridgeConfig.DefaultPath));
        server.Start();
        Console.WriteLine("Running. Press Ctrl+C to stop. (Stop the service first, or the port will be in use.)");
        using var done = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.Set(); };
        done.Wait();
        server.Stop();
        return 0;
    }

    private static int PrintFile(string path)
    {
        using FileStream file = File.OpenRead(path);
        return Print(file);
    }

    /// <summary>Sends a job to the printer; a job captured from the driver is translated first.</summary>
    private static int Print(Stream job)
    {
        Log.EchoToConsole = true;
        var config = BridgeConfig.Load(BridgeConfig.DefaultPath);
        using Stream input = PrintJob.Open(job, config, out bool translated);
        long bytes = JobPump.Pump(input, () => new VisaPrinterSink(config.Resource, config.TimeoutMs), config.ChunkBytes);
        Console.WriteLine($"Sent {bytes:N0} bytes to {config.Resource}{(translated ? " (translated from a driver job)" : "")}.");
        return 0;
    }

    private static int Translate(string inPath, string outPath)
    {
        var config = BridgeConfig.Load(BridgeConfig.DefaultPath);
        using FileStream file = File.OpenRead(inPath);
        using Stream input = PrintJob.Open(file, config, out bool translated);
        using FileStream output = File.Create(outPath);
        input.CopyTo(output);
        Console.WriteLine(translated
            ? $"Wrote {output.Length:N0} bytes of printer commands to {outPath}."
            : $"{inPath} is not a job from the ThinkJetGpib driver; copied it unchanged.");
        return 0;
    }

    private static int ExportDriver(string dir)
    {
        Installer.WriteDriverFiles(dir);
        Console.WriteLine($"Wrote the driver files to {Path.GetFullPath(dir)}.");
        return 0;
    }

    private static int Usage()
    {
        Console.WriteLine("""
            Install with ThinkJetGpib-Setup-<version>.exe, and uninstall from Settings > Apps.

            ThinkJetGpib.exe --configure             set up the driver, printer and service again
              --address N | --resource GPIB0::N::INSTR | --port 9100
              --listen-only | --no-listen-only   is the printer's Listen Always switch on?
              --test-page | --no-test-page | --quiet
            ThinkJetGpib.exe --unconfigure [--quiet] remove the printer, driver, service and certificate
            ThinkJetGpib.exe --console               run the bridge in this window (stop the service first)
            ThinkJetGpib.exe --print-file FILE       send FILE to the printer (driver jobs are translated)
            ThinkJetGpib.exe --translate IN OUT      write the printer commands for a captured driver job
            ThinkJetGpib.exe --export-driver DIR     write the driver files (INF, GPD, font DLL) to DIR
            ThinkJetGpib.exe --density-test          print the 96 vs 192 dpi graphics comparison page
            """);
        return 0;
    }

    private static bool Has(string[] args, string flag) =>
        args.Any(a => a.Equals(flag, StringComparison.OrdinalIgnoreCase) ||
                      a.Equals("/" + flag.TrimStart('-'), StringComparison.OrdinalIgnoreCase));

    private static string? Value(string[] args, string flag)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase)) return args[i][(flag.Length + 1)..];
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) return args[i + 1];
        }
        return null;
    }

    private static string[]? Values(string[] args, string flag, int count)
    {
        int i = Array.FindIndex(args, a => a.Equals(flag, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + count < args.Length ? args[(i + 1)..(i + 1 + count)] : null;
    }

    private static int? IntValue(string[] args, string flag) =>
        Value(args, flag) is string s ? int.TryParse(s, out int n) ? n : throw new ArgumentException($"{flag} needs a number, not '{s}'.") : null;
}
