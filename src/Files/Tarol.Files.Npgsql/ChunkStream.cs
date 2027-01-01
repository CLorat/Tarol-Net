namespace Tarol.Files.Npgsql;

/// <summary>A blob's ciphertext, read one chunk row per query (forward only).</summary>
internal sealed class ChunkStream(NpgsqlBlobStore store, string kind, Guid tenant, Guid id, int chunks, long length) : Stream
{
    private byte[] _current = [];
    private int _offset;
    private int _next;
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    /// <summary>The ciphertext's length, known from the header.</summary>
    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_offset == _current.Length && !Load(CancellationToken.None).AsTask().GetAwaiter().GetResult())
            return 0;
        return Copy(buffer);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_offset == _current.Length && !await Load(cancellationToken).ConfigureAwait(false))
            return 0;
        return Copy(buffer.Span);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private int Copy(Span<byte> buffer)
    {
        var n = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsSpan(_offset, n).CopyTo(buffer);
        _offset += n;
        _position += n;
        return n;
    }

    private async ValueTask<bool> Load(CancellationToken cancellationToken)
    {
        while (_next < chunks)
        {
            var index = _next++;
            _current = await store.Chunk(kind, tenant, id, index, cancellationToken).ConfigureAwait(false)
                ?? throw new IOException($"The file {id} of tenant {tenant} was deleted while it was read (chunk {index} of {chunks} is missing).");
            _offset = 0;
            if (_current.Length > 0)
                return true;
        }

        return false;
    }
}
