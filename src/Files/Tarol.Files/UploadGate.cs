using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Tarol.Files;

/// <summary>
/// The uploads of one process, shared by both file stores: how many are received at once, how many wait, and the buffers of those that are cleaned. Whoever is
/// being cleaned never waits for a sender: the upload is in its temporary file by then.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "A SemaphoreSlim holds nothing to release unless its wait handle is asked for, and the public stores that own a gate are not disposable.")]
internal sealed partial class UploadGate(UploadOptions options, ILogger? logger, string? systemDirectory = null)
{
    private readonly SemaphoreSlim _receiving = new(options.MaxReceiving);
    private readonly SemaphoreSlim _cleaning = new(options.MaxCleaning);
    private readonly string _systemDirectory = systemDirectory ?? Path.GetTempPath();
    private readonly Stack<WeakReference<Buffers>> _buffers = new();
    private int _waiting;
    private int _warned;

    /// <summary>How many uploads are in hand.</summary>
    internal int InHand => options.MaxReceiving - _receiving.CurrentCount;

    /// <summary>A place to receive into, or <see langword="null"/> when too many wait or the time is over.</summary>
    public async ValueTask<Place?> Enter(CancellationToken cancellationToken)
    {
        if (await _receiving.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return new Place(_receiving);
        if (options.MaxWait == TimeSpan.Zero)
            return null;
        try
        {
            return Interlocked.Increment(ref _waiting) <= options.MaxWaiting && await _receiving.WaitAsync(options.MaxWait, cancellationToken).ConfigureAwait(false)
                ? new Place(_receiving)
                : null;
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    /// <summary>The turn to hold a whole picture in memory. It is short, and who waits for it was received already, so nobody is refused here.</summary>
    public async ValueTask<Place> Clean(CancellationToken cancellationToken)
    {
        await _cleaning.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Place(_cleaning);
    }

    /// <summary>Buffers for the one whose turn it is: those of an earlier one, unless the garbage collector took them while nobody used them.</summary>
    public Buffers Rent()
    {
        lock (_buffers)
            while (_buffers.TryPop(out var kept))
                if (kept.TryGetTarget(out var buffers))
                    return buffers;
        return new Buffers();
    }

    public void Return(Buffers buffers)
    {
        lock (_buffers)
            _buffers.Push(new WeakReference<Buffers>(buffers));
    }

    public UploadFile Create()
    {
        try
        {
            return UploadFile.OnDisk(options.Directory ?? _systemDirectory);
        }
        catch (Exception e) when (options.Directory is null && e is IOException or UnauthorizedAccessException)
        {
            if (logger is not null && Interlocked.Exchange(ref _warned, 1) == 0)
                InMemory(logger, _systemDirectory, e);
            return UploadFile.InMemory();
        }
    }

    [LoggerMessage(3, LogLevel.Warning, "Uploads are held in memory, because no temporary file can be made in {Directory}. Mount a directory that can be written and name it with LimitUploads(o => o.Directory = …).")]
    private static partial void InMemory(ILogger logger, string directory, Exception exception);

    /// <summary>A place that is free again when it is disposed.</summary>
    public sealed class Place(SemaphoreSlim places) : IDisposable
    {
        private SemaphoreSlim? _places = places;

        public void Dispose() => Interlocked.Exchange(ref _places, null)?.Release();
    }

    /// <summary>Two arrays as long as the largest picture so far, rounded up: for the upload, and for what is kept of it.</summary>
    internal sealed class Buffers
    {
        private const int Step = 1024 * 1024;

        public byte[] Upload { get; private set; } = [];

        public byte[] Cleaned { get; private set; } = [];

        public void Fit(int length)
        {
            if (Upload.Length < length)
                Upload = New(length);
            if (Cleaned.Length < PictureBuffer.LengthFor(length))
                Cleaned = New(PictureBuffer.LengthFor(length));
        }

        private static byte[] New(int length)
            => GC.AllocateUninitializedArray<byte>((int)Math.Min(Array.MaxLength, (length + (long)Step - 1) / Step * Step));
    }
}
