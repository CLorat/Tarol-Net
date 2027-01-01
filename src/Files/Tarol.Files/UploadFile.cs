using System.Diagnostics.CodeAnalysis;

namespace Tarol.Files;

/// <summary>
/// Where the encrypted bytes of one upload are until the provider has them. On disk the file has no name any more once it is open (Windows deletes it with its last
/// handle), so nothing is left behind when the process is killed; only its owner could open it in the moment before.
/// </summary>
internal sealed class UploadFile : IDisposable
{
    private const int Block = 64 * 1024;                                        // below the size from which the garbage collector keeps arrays apart

    private readonly FileStream? _file;
    private readonly List<byte[]>? _blocks;

    private UploadFile(FileStream? file, List<byte[]>? blocks) => (_file, _blocks) = (file, blocks);

    /// <summary>How many bytes were written.</summary>
    public long Length { get; private set; }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The file is disposed here when its name can't be removed, else by the upload that owns it.")]
    public static UploadFile OnDisk(string directory)
    {
        var path = Path.Combine(directory, "tarol-upload-" + Guid.NewGuid().ToString("N"));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, BufferSize = 0 };
        if (OperatingSystem.IsWindows())
        {
            options.Options = FileOptions.DeleteOnClose;
            return new UploadFile(new FileStream(path, options), null);
        }

        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var file = new FileStream(path, options);
        try
        {
            File.Delete(path);
            return new UploadFile(file, null);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public static UploadFile InMemory() => new(null, []);

    /// <summary>Starts again at the front.</summary>
    public void Clear() => Length = 0;

    public void Append(ReadOnlySpan<byte> bytes)
    {
        if (_file is not null)
        {
            RandomAccess.Write(_file.SafeFileHandle, bytes, Length);
            Length += bytes.Length;
            return;
        }

        while (!bytes.IsEmpty)
        {
            var (block, at) = ((int)(Length / Block), (int)(Length % Block));
            if (block == _blocks!.Count)
                _blocks.Add(new byte[Block]);
            var part = bytes[..Math.Min(bytes.Length, Block - at)];
            part.CopyTo(_blocks[block].AsSpan(at));
            bytes = bytes[part.Length..];
            Length += part.Length;
        }
    }

    /// <summary>Reads from <paramref name="offset"/> on; 0 at the end.</summary>
    public int Read(Span<byte> target, long offset)
    {
        target = target[..(int)Math.Min(target.Length, Math.Max(0, Length - offset))];
        if (target.IsEmpty)
            return 0;
        if (_file is not null)
            return RandomAccess.Read(_file.SafeFileHandle, target, offset);
        return FromMemory(target, offset);
    }

    public ValueTask<int> ReadAsync(Memory<byte> target, long offset, CancellationToken cancellationToken)
    {
        target = target[..(int)Math.Min(target.Length, Math.Max(0, Length - offset))];
        if (target.IsEmpty)
            return ValueTask.FromResult(0);
        return _file is not null ? RandomAccess.ReadAsync(_file.SafeFileHandle, target, offset, cancellationToken) : ValueTask.FromResult(FromMemory(target.Span, offset));
    }

    public void Dispose() => _file?.Dispose();

    private int FromMemory(Span<byte> target, long offset)
    {
        var part = _blocks![(int)(offset / Block)].AsSpan((int)(offset % Block));
        part = part[..Math.Min(part.Length, target.Length)];
        part.CopyTo(target);
        return part.Length;
    }
}

/// <summary>What was written to an <see cref="UploadFile"/>, for the provider: it has a length and can be read again, for one that tries twice.</summary>
internal sealed class UploadFileStream(UploadFile file) : Stream
{
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => file.Length;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = file.Read(buffer, _position);
        _position += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await file.ReadAsync(buffer, _position, cancellationToken).ConfigureAwait(false);
        _position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = offset + (origin switch { SeekOrigin.Begin => 0, SeekOrigin.Current => _position, _ => Length });
        return _position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
