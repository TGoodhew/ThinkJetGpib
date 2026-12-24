using System.Diagnostics;
using System.Net.Sockets;

namespace ThinkJetGpib.Bridge;

/// <summary>
/// Receives one job from the Windows printer port, on its own thread, into a temporary file, and
/// gives it back as a stream that can be read while the rest is still arriving.
///
/// The port monitor's behaviour (measured in Windows Sandbox, issue #11) sets the rules:
/// - A job it can't finish sending shows Error after 90 s, so data is always taken at once.
/// - It ends the data, then waits for this end to close the connection, and keeps the job in the
///   Windows queue meanwhile. It waits 120 s if it hears nothing, or 300 s (TcpAckTimeout) if the
///   printer sends something now and then. So a byte goes back every second.
/// - When the job is cancelled, the connection is reset, which only shows when something is sent.
///   Giving up after 300 s looks the same, so the time is what tells them apart.
/// </summary>
public sealed class JobReceiver : Stream
{
    /// <summary>How long the port monitor waits for a sent job, unless TcpAckTimeout in the registry says otherwise.</summary>
    public static readonly TimeSpan DefaultPatience = TimeSpan.FromSeconds(300);
    /// <summary>A reset this close to the end of the port monitor's patience isn't a cancel.</summary>
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReceiveTimeout = TimeSpan.FromMinutes(5);

    private readonly Socket _socket;
    private readonly TimeSpan _patience;
    private readonly TimeSpan _heartbeat;
    private readonly FileStream _file;
    private readonly Thread _thread;
    private readonly ManualResetEvent _closing = new(false);
    private readonly object _gate = new();
    private long _received;
    private long _position;
    private bool _complete;
    private Exception? _error;
    private volatile bool _cancelled;
    private int _disposed;

    public JobReceiver(Socket socket, TimeSpan patience, TimeSpan heartbeat)
    {
        _socket = socket;
        _patience = patience;
        _heartbeat = heartbeat;
        _socket.ReceiveTimeout = (int)ReceiveTimeout.TotalMilliseconds;
        _socket.SendTimeout = 1000;
        _file = new FileStream(Path.Combine(Path.GetTempPath(), $"ThinkJetGpib-{Guid.NewGuid():N}.job"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        _thread = new Thread(Run) { IsBackground = true, Name = "ThinkJetGpib receive" };
        _thread.Start();
    }

    /// <summary>True once the job has been cancelled in Windows.</summary>
    public bool Cancelled => _cancelled;

    private void Run()
    {
        try
        {
            var buffer = new byte[64 * 1024];
            int n;
            while ((n = _socket.Receive(buffer)) > 0)
            {
                lock (_gate)
                {
                    _file.Position = _received;
                    _file.Write(buffer, 0, n);
                    _received += n;
                    Monitor.PulseAll(_gate);
                }
            }
        }
        catch (Exception ex)
        {
            if (ex is SocketException s && IsReset(s) && !_closing.WaitOne(0)) _cancelled = true;
            lock (_gate)
            {
                _error = ex;
                Monitor.PulseAll(_gate);
            }
            return;
        }
        var sinceEnd = Stopwatch.StartNew();
        lock (_gate)
        {
            _complete = true;
            Monitor.PulseAll(_gate);
        }
        if (_received > 0) WatchForCancel(sinceEnd);
    }

    /// <summary>Until this end closes the connection: keeps the port monitor waiting, and notices
    /// when it goes away.</summary>
    private void WatchForCancel(Stopwatch sinceEnd)
    {
        var one = new byte[1];
        do
        {
            try
            {
                _socket.Send(one);
                _socket.Receive(one); // 0 while the port monitor is there, an exception after a reset
            }
            catch (SocketException ex) when (!IsReset(ex)) { /* nothing certain; try again */ }
            catch (SocketException)
            {
                if (sinceEnd.Elapsed < _patience - Margin && !_closing.WaitOne(0)) _cancelled = true;
                return;
            }
            catch (ObjectDisposedException) { return; }
        }
        while (!_closing.WaitOne(_heartbeat));
    }

    private static bool IsReset(SocketException ex) => ex.SocketErrorCode
        is SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown or SocketError.NotConnected;

    public override int Read(byte[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            while (true)
            {
                if (_cancelled) throw new OperationCanceledException("The job was cancelled in Windows.");
                if (_position < _received)
                {
                    _file.Position = _position;
                    int n = _file.Read(buffer, offset, (int)Math.Min(count, _received - _position));
                    _position += n;
                    return n;
                }
                if (_error != null) throw new IOException($"Receiving the job failed: {_error.Message}", _error);
                if (_complete) return 0;
                Monitor.Wait(_gate);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        // Whatever reads the job closes it too, so this can be called more than once.
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _closing.Set();
            _socket.Dispose(); // also ends a Receive in progress
            _thread.Join();
            _file.Dispose();
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
