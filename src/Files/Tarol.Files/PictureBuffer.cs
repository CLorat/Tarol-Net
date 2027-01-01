using System.Security.Cryptography;

namespace Tarol.Files;

/// <summary>
/// Where a cleaned picture is written: never longer than the upload and a few headers. Its front is left free, because what belongs there
/// (the picture's turning) is known only when the whole file is read.
/// </summary>
/// <param name="array">At least <see cref="LengthFor"/> the upload; what was written is cleared on <see cref="Dispose"/>.</param>
internal sealed class PictureBuffer(byte[] array) : IDisposable
{
    private const int Front = 96;
    private int _start = Front;
    private int _end = Front;

    public PictureBuffer(int length)
        : this(new byte[LengthFor(length)])
    {
    }

    /// <summary>How large the picture is shown; set when it is cleaned.</summary>
    public PictureSize? Size { get; set; }

    public int Length => _end - _start;

    public ReadOnlyMemory<byte> Memory => array.AsMemory(_start, Length);

    public static int LengthFor(int length) => checked(length + (2 * Front));

    public void Append(ReadOnlySpan<byte> bytes) => bytes.CopyTo(Append(bytes.Length));

    public Span<byte> Append(int count)
    {
        var free = array.AsSpan(_end, count);
        _end += count;
        return free;
    }

    /// <summary>What was written from <paramref name="offset"/> on.</summary>
    public Span<byte> Written(int offset) => array.AsSpan(_start + offset, Length - offset);

    public void Prepend(ReadOnlySpan<byte> bytes)
    {
        _start -= bytes.Length;
        bytes.CopyTo(array.AsSpan(_start));
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(array.AsSpan(0, _end));
}
