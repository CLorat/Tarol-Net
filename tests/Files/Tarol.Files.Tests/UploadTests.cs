using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tarol.Persistence;
using Tarol.Results;

namespace Tarol.Files.Tests;

/// <summary>An upload is received into a temporary file first: a slow one holds nobody up, and a burst doesn't fill the memory.</summary>
public sealed class UploadTests : IDisposable
{
    private readonly Lab _lab = new();
    private readonly string _directory = Directory.CreateTempSubdirectory("tarol-uploads-").FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _lab.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private (FileStore Files, UploadGate Gate) Store(UploadOptions? options = null, IBlobStore? blobs = null)
    {
        options ??= new UploadOptions();
        options.Directory ??= _directory;
        var gate = new UploadGate(options, null);
        return (new FileStore(blobs ?? _lab.Blobs, _lab.Keys, _lab.Time, gate), gate);
    }

    private Task<Result<FileRef>> Put(FileStore files, Stream content, FileRules? rules = null, CancellationToken? cancellation = null)
        => files.Put(_lab.TenantA, content, null, rules ?? FileRules.Photos, cancellation ?? Ct).AsTask();

    private static string CodeOf(Result<FileRef> result) => result.TryGetValue(out Violation? violation) && violation is Error error ? error.Code : "stored";

    [Fact]
    public async Task A_slow_upload_Should_hold_up_nobody()
    {
        var (files, gate) = Store(new UploadOptions { MaxCleaning = 1 });
        using var slow = new SlowStream(Pictures.Jpeg);
        var waiting = Put(files, slow, FileRules.Pictures);
        await slow.Asked.WaitAsync(Ct);

        for (var i = 0; i < 3; i++)
            CodeOf(await Put(files, new MemoryStream(Pictures.Jpeg), FileRules.Pictures).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBe("stored");
        waiting.IsCompleted.ShouldBeFalse();
        gate.InHand.ShouldBe(1);

        slow.Finish();
        CodeOf(await waiting).ShouldBe("stored");
        gate.InHand.ShouldBe(0);
    }

    [Fact]
    public async Task One_too_many_Should_be_told_so_before_anything_of_it_is_read()
    {
        var (files, _) = Store(new UploadOptions { MaxReceiving = 1, MaxWaiting = 1, MaxWait = TimeSpan.FromMinutes(1) });
        using var slow = new SlowStream(Samples.Jpeg());
        var first = Put(files, slow);
        await slow.Asked.WaitAsync(Ct);
        var second = Put(files, new MemoryStream(Samples.Jpeg()));
        var third = new EndlessStream();

        var refused = await Put(files, third);

        CodeOf(refused).ShouldBe(FileErrors.BusyCode);
        refused.TryGetValue(out Violation? violation).ShouldBeTrue();
        violation!.ToHttpStatusCode().ShouldBe(503);
        third.BytesRead.ShouldBe(0);
        second.IsCompleted.ShouldBeFalse();                                     // it waits for the first
        slow.Finish();
        CodeOf(await first).ShouldBe("stored");
        CodeOf(await second).ShouldBe("stored");
    }

    [Fact]
    public async Task One_that_waited_long_enough_Should_be_told_so()
    {
        var (files, gate) = Store(new UploadOptions { MaxReceiving = 1, MaxWait = TimeSpan.FromMilliseconds(50) });
        using var slow = new SlowStream(Samples.Jpeg());
        var first = Put(files, slow);
        await slow.Asked.WaitAsync(Ct);

        CodeOf(await Put(files, new MemoryStream(Samples.Jpeg())).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBe(FileErrors.BusyCode);

        slow.Finish();
        CodeOf(await first).ShouldBe("stored");
        gate.InHand.ShouldBe(0);
    }

    [Fact]
    public async Task A_cancelled_upload_Should_give_its_place_back_and_leave_nothing()
    {
        var (files, gate) = Store(new UploadOptions { MaxReceiving = 1 });
        using var gone = new CancellationTokenSource();
        using var slow = new SlowStream(Samples.Jpeg());
        var receiving = Put(files, slow, cancellation: gone.Token);
        await slow.Asked.WaitAsync(Ct);
        var waiting = Put(files, new MemoryStream(Samples.Jpeg()), cancellation: gone.Token);

        await gone.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(receiving);
        await Should.ThrowAsync<OperationCanceledException>(waiting);
        gate.InHand.ShouldBe(0);
        _lab.Blobs.Count.ShouldBe(0);
        Directory.GetFileSystemEntries(_directory).ShouldBeEmpty();
        CodeOf(await Put(files, new MemoryStream(Samples.Jpeg()))).ShouldBe("stored");
    }

    [Fact]
    public async Task What_is_refused_or_fails_Should_give_its_place_back()
    {
        var (files, gate) = Store(new UploadOptions { MaxReceiving = 1 }, new BrokenBlobs());

        (await Put(files, new MemoryStream())).IsFailure.ShouldBeTrue();
        (await Put(files, new MemoryStream(Samples.Jpeg(3_000)), FileRules.Photos with { MaxBytes = 2_000 })).IsFailure.ShouldBeTrue();
        (await Put(files, new MemoryStream(Samples.Jpeg()), FileRules.Pictures)).IsFailure.ShouldBeTrue();   // no picture behind its first bytes
        await Should.ThrowAsync<IOException>(Put(files, new MemoryStream(Samples.Jpeg())));           // the provider fails

        gate.InHand.ShouldBe(0);
        Directory.GetFileSystemEntries(_directory).ShouldBeEmpty();
    }

    /// <summary>A name that is gone at once can't be left behind by a process that is killed; what the disk held for a moment is ciphertext that only its owner could open.</summary>
    [Fact]
    public async Task The_temporary_file_Should_have_no_name_and_no_readable_content()
    {
        if (!OperatingSystem.IsLinux())
            return;                                                             // it looks at the process's open files in /proc
        var (files, _) = Store();
        var content = Samples.Jpeg((2 * FileCipher.ChunkSize) + 10);
        using var slow = new SlowStream(content, before: content.Length - 5);                         // all but its end is there
        var receiving = Put(files, slow);
        await slow.Asked.WaitAsync(Ct);

        Directory.GetFileSystemEntries(_directory).ShouldBeEmpty();
        var open = Directory.GetFiles("/proc/self/fd").Single(fd => new FileInfo(fd).LinkTarget?.StartsWith(_directory, StringComparison.Ordinal) == true);
        File.GetUnixFileMode(open).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using var cat = Process.Start(new ProcessStartInfo("cat", $"/proc/{Environment.ProcessId}/fd/{Path.GetFileName(open)}") { RedirectStandardOutput = true }).ShouldNotBeNull();
        var held = await Samples.ReadAll(cat.StandardOutput.BaseStream);         // another program: .NET keeps a file that isn't shared from its own code too
        held.Length.ShouldBeGreaterThan(FileCipher.ChunkSize);
        for (var at = 0; at < FileCipher.ChunkSize; at += 997)
            held.AsSpan().IndexOf(content.AsSpan(at, 16)).ShouldBe(-1);

        slow.Finish();
        CodeOf(await receiving).ShouldBe("stored");
    }

    [Fact]
    public async Task Pictures_cleaned_at_once_Should_share_the_buffers_of_one_which_keep_nothing()
    {
        var (files, gate) = Store(new UploadOptions { MaxCleaning = 1 });
        var buffers = gate.Rent();
        buffers.Fit(Pictures.Jpeg.Length);
        buffers.Upload.AsSpan().Fill(0xEE);
        buffers.Cleaned.AsSpan().Fill(0xEE);
        gate.Return(buffers);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => Put(files, new MemoryStream(i % 2 == 0 ? Pictures.Jpeg : Pictures.Png), FileRules.Pictures), Ct)));

        results.ShouldAllBe(static r => CodeOf(r) == "stored");
        gate.Rent().ShouldBeSameAs(buffers);
        gate.Rent().Upload.Length.ShouldBe(0);                                  // nobody made a second pair
        buffers.Upload.Distinct().Order().ToArray().ShouldBe([0x00, 0xEE]);               // what was used is cleared
        buffers.Cleaned.Distinct().Order().ToArray().ShouldBe([0x00, 0xEE]);
    }

    [Fact]
    public async Task A_provider_Should_get_a_stream_it_can_measure_and_read_twice()
    {
        var twice = new TwiceBlobs();
        var content = Samples.Jpeg(100_000);
        var (files, _) = Store(blobs: twice);

        var file = (await Put(files, new MemoryStream(content))).GetValueOrThrow();

        twice.Length.ShouldBe(FileCipher.CiphertextLength(content.Length));
        twice.Second.ShouldBe(twice.First);
        file.Length.ShouldBe(content.Length);
    }

    [Theory]
    [InlineData(100)]
    [InlineData((2 * FileCipher.ChunkSize) + 9)]
    public async Task Without_a_directory_to_write_to_Should_hold_it_in_memory_and_warn_once(int length)
    {
        using var log = new Warnings();
        var gate = new UploadGate(new UploadOptions(), log, Path.Combine(_directory, "nowhere"));
        var files = new FileStore(_lab.Blobs, _lab.Keys, _lab.Time, gate);
        var content = Samples.Jpeg(length);

        var file = (await Put(files, new MemoryStream(content))).GetValueOrThrow();
        CodeOf(await Put(files, new MemoryStream(Pictures.Jpeg), FileRules.Pictures)).ShouldBe("stored");   // read and written again, in place

        (await Samples.ReadAll((await files.Open(_lab.TenantA, file, Ct)).GetValueOrThrow())).ShouldBe(content);
        log.Lines.ShouldHaveSingleItem().ShouldContain("nowhere");
        _lab.Blobs.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_cleaned_picture_Should_be_stored_under_another_key_than_its_upload()
    {
        var (files, _) = Store();
        var file = (await Put(files, new MemoryStream(Pictures.Jpeg), FileRules.Pictures)).GetValueOrThrow();
        var opened = await Samples.ReadAll((await files.Open(_lab.TenantA, file, Ct)).GetValueOrThrow());
        opened.Length.ShouldBeLessThan(Pictures.Jpeg.Length);
        file.Sha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(opened)));
    }

    [Fact]
    public async Task LimitUploads_Should_hold_for_both_stores_and_be_called_once()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IKeyStore>(_lab.Keys);
        var builder = Builder(services).AddFiles().UseInMemoryBlobStore().LimitUploads(o => (o.MaxReceiving, o.MaxWait) = (1, TimeSpan.Zero));
        builder.AddScopedFiles();
        services.AddSingleton(new FileKeepers([]));
        await using var provider = services.BuildServiceProvider();
        var (files, scoped) = (provider.GetRequiredService<IFileStore>(), new ScopedFileStore(provider.GetRequiredService<IScopedBlobStore>(), _lab.Keys, _lab.Time, provider.GetRequiredService<UploadGate>()));
        using var slow = new SlowStream(Samples.Jpeg());
        var first = files.Put(_lab.TenantA, slow, null, FileRules.Photos, Ct).AsTask();
        await slow.Asked.WaitAsync(Ct);

        var second = await scoped.Put(_lab.TenantA, "bike/1", new MemoryStream(Samples.Jpeg()), null, FileRules.Photos, Ct);

        second.TryGetValue(out Violation? violation).ShouldBeTrue();
        violation.ShouldBeOfType<Error>().Code.ShouldBe(FileErrors.BusyCode);
        slow.Finish();
        CodeOf(await first).ShouldBe("stored");
        Should.Throw<InvalidOperationException>(() => builder.LimitUploads(static _ => { })).Message.ShouldContain("once");
    }

    [Theory]
    [InlineData(0, 1, 0, 0)]
    [InlineData(1, 0, 0, 0)]
    [InlineData(1, 1, -1, 0)]
    [InlineData(1, 1, 0, -1)]
    public void Limits_out_of_range_Should_be_refused(int receiving, int cleaning, int waiting, int seconds)
        => Should.Throw<InvalidOperationException>(() => Builder(new ServiceCollection()).LimitUploads(o =>
            (o.MaxReceiving, o.MaxCleaning, o.MaxWaiting, o.MaxWait) = (receiving, cleaning, waiting, TimeSpan.FromSeconds(seconds)))).Message.ShouldContain("UploadOptions");

    [Fact]
    public void A_directory_that_is_named_Should_be_there()
        => Should.Throw<InvalidOperationException>(() => Builder(new ServiceCollection()).LimitUploads(o => o.Directory = Path.Combine(_directory, "nowhere"))).Message.ShouldContain("nowhere");

    private static TarolBuilder Builder(IServiceCollection services)
    {
        var json = new JsonSerializerOptions(FilesJson.Default.Options);
        return new TarolBuilder(services, json, new EventCodec(json));
    }

    /// <summary>A sender that stops after <paramref name="before"/> bytes until it is told to finish.</summary>
    private sealed class SlowStream(byte[] content, int before = 5) : Stream
    {
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _at;

        public Task Asked => _asked.Task;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public void Finish() => _finish.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at >= before)
            {
                _asked.TrySetResult();
                await _finish.Task.WaitAsync(cancellationToken);
            }

            var read = Math.Min(buffer.Length, (_at < before ? before : content.Length) - _at);
            content.AsMemory(_at, read).CopyTo(buffer);
            _at += read;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BrokenBlobs : IBlobStore
    {
        public ValueTask Put(BlobInfo info, Stream ciphertext, CancellationToken cancellationToken) => throw new IOException("no space");

        public ValueTask<StoredBlob?> Open(Guid tenant, Guid id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<bool> Delete(Guid tenant, Guid id, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>A provider that sends twice, as one over a network does when the first time fails.</summary>
    private sealed class TwiceBlobs : IBlobStore
    {
        public long Length { get; private set; }

        public byte[] First { get; private set; } = [];

        public byte[] Second { get; private set; } = [];

        public async ValueTask Put(BlobInfo info, Stream ciphertext, CancellationToken cancellationToken)
        {
            Length = ciphertext.Length;
            First = new byte[Length];
            await ciphertext.ReadExactlyAsync(First, cancellationToken);
            (await ciphertext.ReadAsync(new byte[1], cancellationToken)).ShouldBe(0);
            ciphertext.Seek(0, SeekOrigin.Begin);
            Second = new byte[Length];
#pragma warning disable CA1849 // the synchronous read is checked too
            ciphertext.ReadExactly(Second);
#pragma warning restore CA1849
        }

        public ValueTask<StoredBlob?> Open(Guid tenant, Guid id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<bool> Delete(Guid tenant, Guid id, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Warnings : ILogger, IDisposable
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Lines.Add(formatter(state, exception));
        }

        public void Dispose()
        {
        }
    }
}
