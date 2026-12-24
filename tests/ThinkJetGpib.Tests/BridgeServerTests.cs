using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using ThinkJetGpib.Bridge;
using Xunit;

namespace ThinkJetGpib.Tests;

/// <summary>
/// The bridge with a stand-in printer and a client that behaves like the Windows port monitor:
/// send the job, end the data, wait for the bridge to close (issue #11).
/// </summary>
public sealed class BridgeServerTests : IDisposable
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(15);
    private readonly string _log = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "bridge.log");
    private readonly FakePrinter _printer = new();
    private BridgeServer? _server;

    public BridgeServerTests() => Log.FilePath = _log; // never this PC's real log

    public void Dispose()
    {
        _printer.Ready.Set();
        _server?.Stop();
        if (Directory.Exists(Path.GetDirectoryName(_log))) Directory.Delete(Path.GetDirectoryName(_log)!, true);
    }

    /// <summary>Writes wait while Ready is unset, giving up when the bridge says so, like
    /// <see cref="VisaPrinterSink"/> with the printer out of paper.</summary>
    private sealed class FakePrinter
    {
        private readonly StringBuilder _printed = new();
        public ManualResetEvent Ready { get; } = new(true);
        public string Printed { get { lock (_printed) return _printed.ToString(); } }
        public void Clear() { lock (_printed) _printed.Append("<clear>"); }
        public IPrinterSink Open(Func<bool> abandon) => new Sink(this, abandon);

        private sealed class Sink(FakePrinter printer, Func<bool> abandon) : IPrinterSink
        {
            public void Write(ReadOnlySpan<byte> data, bool last)
            {
                while (!printer.Ready.WaitOne(20))
                    if (abandon()) throw new OperationCanceledException();
                lock (printer._printed) printer._printed.Append(Encoding.ASCII.GetString(data));
            }
            public void Dispose() { }
        }
    }

    private void Start(double patienceSeconds = 300)
    {
        var config = new BridgeConfig { Port = 0, ChunkBytes = 16 };
        _server = new BridgeServer(config, _printer.Open, _printer.Clear, TimeSpan.FromSeconds(patienceSeconds));
        _server.Start();
    }

    private Socket Connect()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { SendTimeout = 5000, ReceiveTimeout = 15000 };
        s.Connect(IPAddress.Loopback, _server!.Port);
        return s;
    }

    private Socket Send(string job)
    {
        Socket s = Connect();
        s.Send(Encoding.ASCII.GetBytes(job));
        s.Shutdown(SocketShutdown.Send);
        return s;
    }

    /// <summary>What Windows does when a job is cancelled, or it stops waiting.</summary>
    private static void Reset(Socket s)
    {
        s.LingerState = new LingerOption(true, 0);
        s.Dispose();
    }

    private static void WaitForClose(Socket s)
    {
        var b = new byte[64];
        while (s.Receive(b) > 0) { }
        s.Dispose();
    }

    private static void Until(Func<bool> condition, string what)
    {
        var t = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(t.Elapsed < Soon, $"Timed out waiting: {what}");
            Thread.Sleep(20);
        }
    }

    private bool Logged(string text) => File.Exists(_log) && ReadLog().Contains(text);
    private string ReadLog()
    {
        using var f = new FileStream(_log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(f).ReadToEnd();
    }

    [Fact]
    public void JobsAreTakenWhileAnotherPrintsAndPrintInOrder()
    {
        Start();
        _printer.Ready.Reset();
        Socket first = Send("one ");
        // Bigger than the socket buffers, so this only finishes if the bridge is reading.
        string big = new('x', 20_000_000);
        Socket second = Send(big);
        Socket third = Send(" three");
        _printer.Ready.Set();
        WaitForClose(first); WaitForClose(second); WaitForClose(third);
        Assert.Equal("one " + big + " three", _printer.Printed);
    }

    [Fact]
    public void TheConnectionStaysOpenWithAStatusByteUntilTheJobHasPrinted()
    {
        Start();
        _printer.Ready.Reset();
        using Socket s = Send("page");
        var b = new byte[1];
        Assert.Equal(1, s.Receive(b));
        Assert.Equal(1, s.Receive(b)); // and another a second later: still open
        Assert.Equal("", _printer.Printed);
        _printer.Ready.Set();
        WaitForClose(s);
        Assert.Equal("page", _printer.Printed);
    }

    [Fact]
    public void CancellingThePrintingJobClearsThePrinterAndTheNextJobPrints()
    {
        Start();
        _printer.Ready.Reset();
        Socket first = Send("cancel me");
        first.Receive(new byte[1]);
        Socket second = Send("next");
        Reset(first);
        Until(() => _printer.Printed == "<clear>", "the cancel");
        Assert.True(Logged("Job cancelled in Windows after"));
        _printer.Ready.Set();
        WaitForClose(second);
        Assert.Equal("<clear>next", _printer.Printed);
    }

    [Fact]
    public void AWaitingJobThatIsCancelledNeverReachesThePrinter()
    {
        Start();
        _printer.Ready.Reset();
        Socket first = Send("one ");
        Socket second = Send("two ");
        Socket third = Send("three");
        second.Receive(new byte[1]);
        Reset(second);
        Thread.Sleep(2500); // the bridge looks once a second
        _printer.Ready.Set();
        WaitForClose(first); WaitForClose(third);
        Assert.Equal("one three", _printer.Printed);
        Assert.True(Logged("cancelled in Windows before it printed"));
    }

    [Fact]
    public void AJobIsHeldNotDroppedWhenWindowsStopsWaiting()
    {
        Start(patienceSeconds: 6); // resets from 1 s after the end of the data are not cancels
        _printer.Ready.Reset();
        Socket s = Send("long page");
        Thread.Sleep(1500);
        Reset(s);
        Thread.Sleep(2500);
        Assert.Equal("", _printer.Printed);
        _printer.Ready.Set(); // paper loaded
        Until(() => _printer.Printed == "long page", "the held job");
    }

    [Fact]
    public void AJobResetWhileItIsArrivingIsAbandoned()
    {
        Start();
        Socket s = Connect();
        s.Send(Encoding.ASCII.GetBytes(new string('x', 100)));
        Until(() => _printer.Printed.Length > 0, "the start of the job");
        Reset(s);
        Until(() => _printer.Printed.EndsWith("<clear>"), "the clear");
        WaitForClose(Send("next"));
        Assert.EndsWith("<clear>next", _printer.Printed);
    }

    [Fact]
    public void AnEmptyConnectionIsIgnored()
    {
        Start();
        Connect().Dispose();
        WaitForClose(Send("page"));
        Assert.Equal("page", _printer.Printed);
    }
}
