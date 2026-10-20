using System.ServiceProcess;
using ThinkJetGpib.Bridge;
using ThinkJetGpib.Driver;
using ThinkJetGpib.Setup;

namespace ThinkJetGpib;

/// <summary>
/// One exe, several jobs:
///   ThinkJetGpibSetup.exe [--address N] [--resource R] [--port P] [--test-page|--no-test-page] [--quiet]
///                                   install (the default)
///   ThinkJetGpib.exe --uninstall [--quiet]    remove everything
///   ThinkJetGpib.exe --service                run as the bridge service (the SCM starts it this way)
///   ThinkJetGpib.exe --console                run the bridge in this window, for debugging
///   ThinkJetGpib.exe --print-file FILE        send a file to the printer, bypassing Windows (a job
///                                             captured from the driver is translated first)
///   ThinkJetGpib.exe --translate IN OUT       write the printer commands for a captured job to a file
///   ThinkJetGpib.exe --export-driver DIR      write the driver files (INF, GPD, font DLL) to a folder
/// </summary>
internal static class Program
{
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
            if (Has(args, "--help") || Has(args, "-h") || Has(args, "/?")) return Usage();

            var options = new SetupOptions
            {
                Address = IntValue(args, "--address"),
                Resource = Value(args, "--resource"),
                Port = IntValue(args, "--port"),
                TestPage = Has(args, "--test-page") ? true : Has(args, "--no-test-page") ? false : null,
                Quiet = Has(args, "--quiet"),
            };
            var installer = new Installer(options);
            return Has(args, "--uninstall") ? installer.Uninstall() : installer.Install();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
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
        using FileStream file = File.OpenRead(path);
        using Stream input = PrintJob.Open(file, config, out bool translated);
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
            ThinkJetGpibSetup.exe                    install (asks for the GPIB address)
              --address N | --resource GPIB0::N::INSTR | --port 9100
              --test-page | --no-test-page | --quiet
            ThinkJetGpib.exe --uninstall [--quiet]   remove the printer, driver, service and certificate
            ThinkJetGpib.exe --console               run the bridge in this window (stop the service first)
            ThinkJetGpib.exe --print-file FILE       send FILE to the printer (driver jobs are translated)
            ThinkJetGpib.exe --translate IN OUT      write the printer commands for a captured driver job
            ThinkJetGpib.exe --export-driver DIR     write the driver files (INF, GPD, font DLL) to DIR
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
