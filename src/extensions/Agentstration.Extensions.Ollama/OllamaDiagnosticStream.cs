namespace Agentstration.Extensions.Ollama;

// Observe only the bytes OllamaSharp actually reads. Never wait for the next chunk or change its size.
internal sealed class OllamaDiagnosticStream(Stream source, HttpContent owner, OllamaToolTrace trace) : Stream
{
    private const int LineLimit = 512 * 1024;
    private readonly MemoryStream line = new();
    private bool skipping;

    private void Observe(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty && line.Length > 0) FinishLine();
        while (!bytes.IsEmpty)
        {
            var end = bytes.IndexOf((byte)'\n');
            var part = end < 0 ? bytes : bytes[..end];
            if (line.Length + part.Length > LineLimit)
            {
                trace.Incomplete = true;
                skipping = true;
            }
            if (!skipping) line.Write(part);
            if (end < 0) break;
            FinishLine();
            bytes = bytes[(end + 1)..];
        }
    }

    private void FinishLine()
    {
        if (!skipping && line.Length > 0)
            trace.ReadNativeLine(line.GetBuffer().AsMemory(0, (int)line.Length));
        line.SetLength(0);
        skipping = false;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var count = source.Read(buffer);
        if (!buffer.IsEmpty) Observe(buffer[..count]);
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = await source.ReadAsync(buffer, cancellationToken);
        if (!buffer.IsEmpty) Observe(buffer.Span[..count]);
        return count;
    }

    protected override void Dispose(bool disposing)
    {
        // The deadline can close the HTTP body concurrently with an outstanding read.
        if (disposing) owner.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => source.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
