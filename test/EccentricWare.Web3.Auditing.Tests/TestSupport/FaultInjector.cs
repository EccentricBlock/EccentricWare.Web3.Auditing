using Microsoft.Win32.SafeHandles;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>What a stream does to one write.</summary>
internal enum StreamFault
{
    None,

    /// <summary>Throws before any byte reaches the file.</summary>
    ThrowBeforeWrite,

    /// <summary>Writes the first half of the line to the file, then throws.</summary>
    PartialWriteThenThrow,

    /// <summary>Writes the whole line to the file, then throws, so the line is complete but the writer cannot know.</summary>
    FullWriteThenThrow,

    /// <summary>Accepts the bytes into the stream's buffer, then throws from <c>Flush</c>. The bytes still reach the file when the stream is disposed.</summary>
    ThrowOnFlush,
}

/// <summary>
/// The failure seam for <see cref="JsonlAuditWriter"/>: it opens real files, wrapped in a stream that can fail a chosen write,
/// block a write until released, or fail to close, and it can refuse to open or delete a file. A real file system cannot fail a
/// write on demand, and the rule "any failure during or after the write is UNKNOWN" needs one.
/// </summary>
internal sealed class FaultInjector : IDisposable
{
    private readonly Dictionary<int, StreamFault> _writeFaults = [];
    private int _opens;
    private int _writes;
    private int _flushes;
    private int _failNextOpens;

    /// <summary>The paths of the files opened so far, in order; a file opened again is in the list again.</summary>
    public List<string> OpenedPaths { get; } = [];

    /// <summary>The mode every new file gets, as on a mount that fixes the modes.</summary>
    public UnixFileMode? NewFileMode { get; set; }

    /// <summary>The paths the writer asked to delete, in order, whether or not the deletion was allowed.</summary>
    public List<string> DeleteAttempts { get; } = [];

    /// <summary>Releases one count each time a write begins, before it can block.</summary>
    public SemaphoreSlim WriteEntered { get; } = new(0);

    /// <summary>While set, every write blocks here after signalling <see cref="WriteEntered"/>.</summary>
    public ManualResetEventSlim? WriteGate { get; set; }

    /// <summary>Runs after a write that was not faulted, still inside the write call.</summary>
    public Action? AfterWrite { get; set; }

    /// <summary>When true, disposing a stream disposes the file and then throws.</summary>
    public bool ThrowOnDispose { get; set; }

    /// <summary>Decides, by path, whether a deletion throws an <see cref="IOException"/>.</summary>
    public Func<string, bool>? FailDelete { get; set; }

    public int Opens => Volatile.Read(ref _opens);

    public int Writes => Volatile.Read(ref _writes);

    public int Flushes => Volatile.Read(ref _flushes);

    /// <summary>The next <paramref name="count"/> opens throw an <see cref="IOException"/> without creating a file.</summary>
    public void FailNextOpens(int count) => Volatile.Write(ref _failNextOpens, count);

    /// <summary>The <paramref name="ordinal"/>th write (1-based, counted over every file) suffers <paramref name="fault"/>.</summary>
    public void FaultWrite(int ordinal, StreamFault fault) => _writeFaults[ordinal] = fault;

    public (Stream Stream, SafeFileHandle Handle) Open(string path, FileMode mode)
    {
        Interlocked.Increment(ref _opens);
        if (Volatile.Read(ref _failNextOpens) > 0)
        {
            Interlocked.Decrement(ref _failNextOpens);
            throw new IOException("injected: the file could not be opened");
        }

        // The writer's own opener, so that the way it opens a new file and one it left behind is what the tests run.
        (Stream inner, SafeFileHandle handle) = JsonlAuditWriter.OpenFileStream(path, mode);
        if (mode == FileMode.CreateNew && NewFileMode is { } fixedMode && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(handle, fixedMode);
        }

        lock (OpenedPaths)
        {
            OpenedPaths.Add(path);
        }

        return (new FaultyStream(this, inner), handle);
    }

    public void Delete(string path)
    {
        lock (DeleteAttempts)
        {
            DeleteAttempts.Add(path);
        }

        if (FailDelete?.Invoke(path) == true)
        {
            throw new IOException("injected: the file could not be deleted");
        }

        File.Delete(path);
    }

    public void Dispose()
    {
        WriteGate?.Set();
        WriteEntered.Dispose();
    }

    private StreamFault NextWriteFault()
    {
        int ordinal = Interlocked.Increment(ref _writes);
        return _writeFaults.GetValueOrDefault(ordinal);
    }

    private sealed class FaultyStream(FaultInjector injector, Stream inner) : Stream
    {
        private bool _failFlush;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            StreamFault fault = injector.NextWriteFault();
            injector.WriteEntered.Release();
            injector.WriteGate?.Wait();

            switch (fault)
            {
                case StreamFault.ThrowBeforeWrite:
                    throw new IOException("injected: the write failed");
                case StreamFault.PartialWriteThenThrow:
                    inner.Write(buffer[..(buffer.Length / 2)]);
                    inner.Flush();
                    throw new IOException("injected: the write failed part way");
                case StreamFault.FullWriteThenThrow:
                    inner.Write(buffer);
                    inner.Flush();
                    throw new IOException("injected: the write failed after the bytes were written");
                case StreamFault.ThrowOnFlush:
                    inner.Write(buffer);
                    _failFlush = true;
                    return;
                default:
                    inner.Write(buffer);
                    injector.AfterWrite?.Invoke();
                    return;
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Flush()
        {
            Interlocked.Increment(ref injector._flushes);
            if (_failFlush)
            {
                throw new IOException("injected: the flush failed");
            }

            inner.Flush();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                if (injector.ThrowOnDispose)
                {
                    throw new IOException("injected: the file could not be closed");
                }
            }

            base.Dispose(disposing);
        }
    }
}
