namespace ThinkJetGpib.Bridge;

/// <summary>
/// Decides how a job reaches the printer. Jobs from the ThinkJetGpib driver start with
/// <see cref="LayoutParser.Signature"/> and are translated page by page; anything else (a file
/// sent with --print-file, or raw ThinkJet commands) goes to the printer unchanged.
/// </summary>
public static class PrintJob
{
    /// <summary>The bytes to send to the printer for the job read from <paramref name="input"/>.</summary>
    public static Stream Open(Stream input, BridgeConfig config, out bool translated)
    {
        byte[] head = ReadUpTo(input, LayoutParser.Signature.Length);
        Stream whole = new PrefixedStream(head, input);
        translated = head.AsSpan().SequenceEqual(LayoutParser.Signature);
        return translated ? new PagedStream(Translate(whole, config.HighDensityGraphics)) : whole;
    }

    private static IEnumerable<byte[]> Translate(Stream job, bool highDensity)
    {
        var renderer = new PageRenderer(highDensity);
        yield return renderer.JobStart();
        foreach (LayoutPage page in new LayoutParser(job).Pages())
            yield return renderer.Render(page);
    }

    /// <summary>Saves a copy of each job's bytes as it is read, for diagnosing what Windows sends.
    /// Connections that send nothing (such as a port check) leave no file.</summary>
    public static Stream Capture(Stream input, string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return input;
        string path = Path.Combine(directory, $"job-{DateTime.Now:yyyyMMdd-HHmmss-fff}.prn");
        return new TeeStream(input, () =>
        {
            Directory.CreateDirectory(directory);
            return File.Create(path);
        });
    }

    private static byte[] ReadUpTo(Stream input, int count)
    {
        byte[] buffer = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = input.Read(buffer, read, count - read);
            if (n == 0) break;
            read += n;
        }
        return buffer[..read];
    }

    /// <summary>Base for the read-only, forward-only streams here.</summary>
    private abstract class ReadStream : Stream
    {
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

    /// <summary>Bytes already read, then the rest of the stream.</summary>
    private sealed class PrefixedStream(byte[] prefix, Stream rest) : ReadStream
    {
        private int _pos;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos < prefix.Length)
            {
                int n = Math.Min(count, prefix.Length - _pos);
                Buffer.BlockCopy(prefix, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }
            return rest.Read(buffer, offset, count);
        }
    }

    /// <summary>A stream over blocks produced on demand, so pages print while later ones are still arriving.</summary>
    private sealed class PagedStream(IEnumerable<byte[]> blocks) : ReadStream
    {
        private readonly IEnumerator<byte[]> _blocks = blocks.GetEnumerator();
        private byte[] _current = Array.Empty<byte>();
        private int _pos;

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (_pos == _current.Length)
            {
                if (!_blocks.MoveNext()) return 0;
                _current = _blocks.Current;
                _pos = 0;
            }
            int n = Math.Min(count, _current.Length - _pos);
            Buffer.BlockCopy(_current, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _blocks.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Copies everything read from <paramref name="input"/> to a stream opened when the
    /// first byte arrives.</summary>
    private sealed class TeeStream(Stream input, Func<Stream> openCopy) : ReadStream
    {
        private Stream? _copy;

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = input.Read(buffer, offset, count);
            if (n > 0) (_copy ??= openCopy()).Write(buffer, offset, n);
            else _copy?.Flush();
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _copy?.Dispose();
            base.Dispose(disposing);
        }
    }
}
