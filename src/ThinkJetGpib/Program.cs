using System.ServiceProcess;
using ThinkJetGpib.Bridge;
using ThinkJetGpib.Setup;

namespace ThinkJetGpib;

/// <summary>
/// ThinkJetGpib.exe is installed by ThinkJetGpib-Setup-&lt;version&gt;.exe (Inno Setup, packaging/), which
/// runs --configure after copying the files and --unconfigure when uninstalling. The modes:
///   --configure [--address N | --resource R] [--port P] [--test-page|--no-test-page] [--quiet]
///                   install the driver, port, printer and bridge service (again: it replaces them)
///   --unconfigure [--quiet]   remove them, the signing certificate and the settings
///   --check                   is NI-VISA there? 0 yes, 3 no (Setup asks before installing)
///   --service                 run as the bridge service (the SCM starts it this way)
///   --console                 run the bridge in this window, for debugging
///   --print-file FILE         send a file straight to the printer, bypassing Windows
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
            if (Has(args, "--check")) return Check();

            var options = new SetupOptions
            {
                Address = IntValue(args, "--address"),
                Resource = Value(args, "--resource"),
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
        var server = new BridgeServer(BridgeConfig.Load(BridgeConfig.DefaultPath));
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
        Log.EchoToConsole = true;
        var config = BridgeConfig.Load(BridgeConfig.DefaultPath);
        using FileStream input = File.OpenRead(path);
        long bytes = JobPump.Pump(input, () => new VisaPrinterSink(config.Resource, config.TimeoutMs), config.ChunkBytes);
        Console.WriteLine($"Sent {bytes:N0} bytes to {config.Resource}.");
        return 0;
    }

    private static int Usage()
    {
        Console.WriteLine("""
            Install with ThinkJetGpib-Setup-<version>.exe, and uninstall from Settings > Apps.

            ThinkJetGpib.exe --configure             set up the driver, printer and service again
              --address N | --resource GPIB0::N::INSTR | --port 9100
              --test-page | --no-test-page | --quiet
            ThinkJetGpib.exe --unconfigure [--quiet] remove the printer, driver, service and certificate
            ThinkJetGpib.exe --console               run the bridge in this window (stop the service first)
            ThinkJetGpib.exe --print-file FILE       send FILE's bytes straight to the printer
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

    private static int? IntValue(string[] args, string flag) =>
        Value(args, flag) is string s ? int.TryParse(s, out int n) ? n : throw new ArgumentException($"{flag} needs a number, not '{s}'.") : null;
}
