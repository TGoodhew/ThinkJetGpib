using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace ThinkJetGpib.Bridge;

/// <summary>
/// Listens on 127.0.0.1:Port (loopback only) for the Windows RAW printer port and sends each job
/// to the printer. Jobs are received as soon as they arrive (<see cref="JobReceiver"/>), so that
/// Windows never sees a stalled port (issue #11), and printed one at a time, in order.
/// </summary>
public sealed class BridgeServer
{
    private readonly BridgeConfig _config;
    private readonly Func<Func<bool>, IPrinterSink> _openPrinter;
    private readonly Action _clearPrinter;
    private readonly TimeSpan _patience;
    private readonly BlockingCollection<JobReceiver> _jobs = new();
    private TcpListener? _listener;
    private Thread? _acceptThread;
    private Thread? _printThread;
    private volatile bool _stopping;

    /// <param name="config">Port, chunk size, capture folder and shading.</param>
    /// <param name="openPrinter">Opens the printer; the function it is given says when to give up.</param>
    /// <param name="clearPrinter">Drops what the printer has buffered, after an abandoned job.</param>
    /// <param name="patience">How long the port monitor waits for a sent job.</param>
    public BridgeServer(BridgeConfig config, Func<Func<bool>, IPrinterSink> openPrinter, Action clearPrinter, TimeSpan patience)
    {
        _config = config;
        _openPrinter = openPrinter;
        _clearPrinter = clearPrinter;
        _patience = patience;
    }

    /// <summary>The port being listened on (the one Windows chose, if the setting is 0).</summary>
    internal int Port => ((IPEndPoint)_listener!.LocalEndpoint).Port;

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, _config.Port);
        _listener.Start();
        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "ThinkJetGpib accept" };
        _printThread = new Thread(PrintLoop) { IsBackground = true, Name = "ThinkJetGpib print" };
        _acceptThread.Start();
        _printThread.Start();
        Log.Info($"Listening on 127.0.0.1:{Port}, printing to {_config.Resource} " +
                 $"({(_config.ListenOnly ? "listen only, " : "")}timeout {_config.TimeoutMs} ms, {_config.ChunkBytes}-byte chunks).");
    }

    public void Stop()
    {
        _stopping = true;
        _listener?.Stop();
        _acceptThread?.Join(TimeSpan.FromSeconds(5));
        _jobs.CompleteAdding();
        _printThread?.Join(TimeSpan.FromSeconds(5));
        Log.Info("Stopped.");
    }

    private void AcceptLoop()
    {
        while (!_stopping)
        {
            try { _jobs.Add(new JobReceiver(_listener!.AcceptSocket(), _patience, TimeSpan.FromSeconds(1))); }
            catch (Exception) when (_stopping) { return; }
            catch (Exception ex)
            {
                Log.Error($"Accept failed: {ex.Message}");
                Thread.Sleep(1000);
            }
        }
    }

    private void PrintLoop()
    {
        foreach (JobReceiver job in _jobs.GetConsumingEnumerable())
            using (job)
                if (!_stopping) RunJob(job);
    }

    private void RunJob(JobReceiver received)
    {
        var timer = Stopwatch.StartNew();
        // Give up on a job only when the service is stopping or the job was cancelled in Windows. A
        // printer that is out of paper or offline just makes the job wait.
        bool Abandon() => _stopping || received.Cancelled;
        bool reachedPrinter = false;
        try
        {
            using Stream captured = PrintJob.Capture(received, _config.CaptureDir);
            using Stream job = PrintJob.Open(captured, _config, out bool translated);
            long bytes = JobPump.Pump(job, () => { reachedPrinter = true; return _openPrinter(Abandon); },
                _config.ChunkBytes, Abandon);
            if (bytes > 0)
                Log.Info($"Printed {(translated ? "driver" : "raw")} job: {bytes:N0} bytes to the printer in {timer.Elapsed.TotalSeconds:F1} s.");
        }
        catch (Exception ex)
        {
            if (received.Cancelled) Log.Info($"Job cancelled in Windows{(reachedPrinter ? $" after {timer.Elapsed.TotalSeconds:F1} s of printing" : " before it printed")}.");
            else Log.Error($"Job abandoned after {timer.Elapsed.TotalSeconds:F1} s: {ex.Message}");
            if (!reachedPrinter) return;
            // Device Clear (ESC E in listen only) stops the printer, empties its buffer and feeds the rest of the page out
            // (Reference Manual, "Resets"), so the next job starts on a new page.
            try { _clearPrinter(); }
            catch (Exception) { /* the bus may be the thing that failed */ }
        }
    }
}
