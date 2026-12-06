using System.Collections.Concurrent;
using System.Text;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// A response body that passes every write and flush through, so a stream still flows, and keeps what was written so
/// that what the browser received can be scanned for the canary secrets once the response ends.
/// </summary>
internal sealed class ScanningResponseBody(Stream inner, string source, ConcurrentQueue<string> findings) : Stream
{
    // Enough for any page, asset or overview; a long stream keeps its latest part, where a leak would show again.
    private const int _maxKept = 4 * 1024 * 1024;

    private readonly MemoryStream _written = new();

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Keep(buffer.Span);
        await inner.WriteAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>Scans what was written; called once the response has ended, however it ended.</summary>
    public void Scan()
    {
        lock (_written)
        {
            SecretScan.Scan(Encoding.UTF8.GetString(_written.GetBuffer(), 0, (int)_written.Length), source, findings);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _written.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Keep(ReadOnlySpan<byte> bytes)
    {
        lock (_written)
        {
            if (_written.Length + bytes.Length > _maxKept)
            {
                Scan();
                _written.SetLength(0);
            }

            _written.Write(bytes);
        }
    }
}
