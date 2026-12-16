using System.Text.Json.Nodes;

namespace Pulse.Llm;

/// <summary>
/// A streamed response handed to the caller byte for byte, recorded as it is read. The
/// span ends at the end of the stream, when reading fails, or when the stream is
/// disposed; disposed before the provider said it was done, the span is marked
/// <c>pulse.stream.incomplete</c>.
/// </summary>
internal sealed class ObservedStream(Stream inner, ModelCall call, IStreamAccumulator accumulator, IChunkDecoder decoder) : Stream
{
    private bool _started;
    private int _finished;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int read;
        try
        {
            read = inner.Read(buffer);
        }
        catch (Exception error)
        {
            Finish(error, complete: false);
            throw;
        }

        Observe(buffer[..read], buffer.Length);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read;
        try
        {
            read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Finish(error, complete: false);
            throw;
        }

        Observe(buffer.Span[..read], buffer.Length);
        return read;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        Finish(null, complete: false);
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Finish(null, complete: false);
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Observe(ReadOnlySpan<byte> bytes, int requested)
    {
        if (bytes.IsEmpty)
        {
            if (requested > 0)
            {
                Finish(null, complete: true); // the end of the stream
            }

            return;
        }

        if (!_started)
        {
            _started = true;
            call.FirstChunk();
        }

        try
        {
            decoder.Feed(bytes, Add);
        }
        catch (Exception error)
        {
            Log.Warn("could not read a streamed response", error);
        }
    }

    private void Add(JsonNode chunk)
    {
        try
        {
            accumulator.Add(chunk);
        }
        catch (Exception error)
        {
            Log.Warn("could not read a stream chunk", error);
        }
    }

    private void Finish(Exception? error, bool complete)
    {
        if (Interlocked.Exchange(ref _finished, 1) == 1)
        {
            return;
        }

        try
        {
            if (complete)
            {
                decoder.Complete(Add);
            }

            accumulator.Finish(call.Span);
            // Clients often stop reading once the provider says it is done, before the stream ends.
            if (!complete && error is null && !decoder.Done && !accumulator.Done)
            {
                call.Span.SetAttribute("pulse.stream.incomplete", true);
            }
        }
        catch (Exception failure)
        {
            Log.Warn("could not read a streamed response", failure);
        }

        call.End(error);
    }
}
