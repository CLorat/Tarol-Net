using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Tarol.Files;

/// <summary>
/// The uploads of one process, shared by both file stores: how many are received at once and how many of them one caller has, how many wait, and the buffers of those
/// that are cleaned. Whoever is being cleaned never waits for a sender: the upload is in its temporary file by then.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "A SemaphoreSlim holds nothing to release unless its wait handle is asked for, and the public stores that own a gate are not disposable.")]
internal sealed partial class UploadGate
{
    private readonly UploadOptions _options;
    private readonly string _directory;
    private readonly long? _memory;                                             // where no file can be made: how many bytes are held at most
    private readonly SemaphoreSlim _cleaning;
    private readonly Stack<WeakReference<Buffers>> _buffers = new();

    private readonly Lock _lock = new();                                        // for everything below
    private readonly LinkedList<Waiter> _waiting = new();
    private readonly Dictionary<Caller, int> _callers = [];
    private int _receiving;
    private long _reserved;

    /// <exception cref="InvalidOperationException">No file can be made in the directory the options name.</exception>
    public UploadGate(UploadOptions options, ILogger? logger, string? systemDirectory = null, long? memory = null)
    {
        _options = options;
        _directory = options.Directory ?? systemDirectory ?? Path.GetTempPath();
        _cleaning = new SemaphoreSlim(options.MaxCleaning);
        try
        {
            UploadFile.OnDisk(_directory).Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (options.Directory is not null)
                throw new InvalidOperationException($"UploadOptions.Directory names {_directory}, where this process can make no file: create it, let the process's user write to it, or leave it out for the system's temporary directory.", e);
            _memory = memory ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4;
            if (logger is not null)
                InMemory(logger, _memory.Value / (1024 * 1024), _directory, e);
        }
    }

    /// <summary>How many uploads are in hand.</summary>
    internal int InHand
    {
        get
        {
            lock (_lock)
                return _receiving;
        }
    }

    /// <summary>
    /// A place to receive at most <paramref name="size"/> bytes into, or <see langword="null"/> when too many wait or the time is over. Who waits comes in turn, but one whose
    /// caller has enough in hand holds up nobody behind it.
    /// </summary>
    public async ValueTask<Place?> Enter(Caller caller, long size, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var waiter = new Waiter(caller, size);
        lock (_lock)
        {
            if (Fits(waiter))
                return Take(waiter);
            if (_options.MaxWait == TimeSpan.Zero || _waiting.Count >= _options.MaxWaiting)
                return null;
            _waiting.AddLast(waiter);
        }

        try
        {
            return await waiter.Granted.Task.WaitAsync(_options.MaxWait, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            bool late;                                                          // it got its place in this very moment
            lock (_lock)
                late = !_waiting.Remove(waiter);
            var place = late ? await waiter.Granted.Task.ConfigureAwait(false) : null;
            if (e is TimeoutException)
                return place;
            place?.Dispose();
            throw;
        }
    }

    private bool Fits(Waiter waiter)
        => _receiving < _options.MaxReceiving
            && _callers.GetValueOrDefault(waiter.Caller) < _options.MaxReceivingPerCaller
            && (_memory is not { } most || _receiving == 0 || waiter.Size <= most - _reserved);

    private Place Take(Waiter waiter)
    {
        _receiving++;
        _reserved += waiter.Size;
        _callers[waiter.Caller] = _callers.GetValueOrDefault(waiter.Caller) + 1;
        return new Place(() => Leave(waiter));
    }

    private void Leave(Waiter gone)
    {
        lock (_lock)
        {
            _receiving--;
            _reserved -= gone.Size;
            if (--_callers[gone.Caller] == 0)
                _callers.Remove(gone.Caller);
            for (var next = _waiting.First; next is not null && _receiving < _options.MaxReceiving;)
            {
                var waiter = next;
                next = next.Next;
                if (!Fits(waiter.Value))
                    continue;
                _waiting.Remove(waiter);
                waiter.Value.Granted.SetResult(Take(waiter.Value));
            }
        }
    }

    /// <summary>The turn to hold a whole picture in memory. It is short, and who waits for it was received already, so nobody is refused here.</summary>
    public async ValueTask<Place> Clean(CancellationToken cancellationToken)
    {
        await _cleaning.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Place(() => _cleaning.Release());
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

    public UploadFile Create() => _memory is null ? UploadFile.OnDisk(_directory) : UploadFile.InMemory();

    [LoggerMessage(3, LogLevel.Warning, "Uploads are held in memory, {Megabytes} MB at once and the others wait, because no temporary file can be made in {Directory}. Mount a directory that can be written and name it with LimitUploads(o => o.Directory = …).")]
    private static partial void InMemory(ILogger logger, long megabytes, string directory, Exception exception);

    /// <summary>Whose upload it is.</summary>
    internal readonly record struct Caller(Guid Tenant, string? Uploader);

    private sealed class Waiter(Caller caller, long size)
    {
        public Caller Caller => caller;

        public long Size => size;

        public TaskCompletionSource<Place> Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A place that is free again when it is disposed.</summary>
    public sealed class Place(Action leave) : IDisposable
    {
        private Action? _leave = leave;

        public void Dispose() => Interlocked.Exchange(ref _leave, null)?.Invoke();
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
