using System.Buffers;
using System.Security.Cryptography;

namespace Tarol.Files;

/// <summary>
/// Where a cleaned picture is written: never longer than the upload and a few headers. Its front is left free, because what belongs there
/// (the picture's turning) is known only when the whole file is read.
/// </summary>
internal sealed class PictureBuffer(int length) : IDisposable
{
    private const int Front = 96;
    private readonly byte[] _array = ArrayPool<byte>.Shared.Rent(length + (2 * Front));
    private int _start = Front;
    private int _end = Front;

    /// <summary>How large the picture is shown; set when it is cleaned.</summary>
    public PictureSize? Size { get; set; }

    public int Length => _end - _start;

    public ReadOnlyMemory<byte> Memory => _array.AsMemory(_start, Length);

    public void Append(ReadOnlySpan<byte> bytes) => bytes.CopyTo(Append(bytes.Length));

    public Span<byte> Append(int count)
    {
        var free = _array.AsSpan(_end, count);
        _end += count;
        return free;
    }

    /// <summary>What was written from <paramref name="offset"/> on.</summary>
    public Span<byte> Written(int offset) => _array.AsSpan(_start + offset, Length - offset);

    public void Prepend(ReadOnlySpan<byte> bytes)
    {
        _start -= bytes.Length;
        bytes.CopyTo(_array.AsSpan(_start));
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_array.AsSpan(0, _end));
        ArrayPool<byte>.Shared.Return(_array);
    }
}
