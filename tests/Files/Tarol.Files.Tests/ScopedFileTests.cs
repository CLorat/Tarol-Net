using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Files.Tests;

/// <summary>A machine with a manual whose text shows pictures.</summary>
public partial class Machine : AggregateRoot<Machine>
{
    public string Manual { get; private set; } = "";

    public static Machine Install()
    {
        var machine = new Machine(Id<Machine>.New());
        machine.Raise(new Installed());
        return machine;
    }

    public void Write(string manual, params Id<IFile>[] pictures) => Raise(new ManualWritten(manual, pictures, [], []));

    public void Draw(Id<IFile>[] pictures, Id<IFile>[] drawings, Id<IFile>[] plans) => Raise(new ManualWritten("see", pictures, drawings, plans));

    public sealed record Installed : Event;
    public sealed record ManualWritten(string Manual, IReadOnlyList<Id<IFile>> Pictures, IReadOnlyList<Id<IFile>> Drawings, IReadOnlyList<Id<IFile>> Plans) : Event;

#pragma warning disable CA1822 // nothing to remember of the installation; the handler is needed all the same
    private void On(Installed e)
    {
    }
#pragma warning restore CA1822

    private void On(ManualWritten e) => Manual = e.Manual;
}

/// <summary>A tool of another module, without files.</summary>
public partial class Tool : AggregateRoot<Tool>;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Machine.Installed)), JsonSerializable(typeof(Machine.ManualWritten))]
internal sealed partial class MachineJson : JsonSerializerContext;

/// <summary>Files with a scope, kept by the events of the in-memory store.</summary>
public sealed class ScopedFileTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2027, 1, 1, 9, 0, 0, TimeSpan.Zero);
    private readonly ConfiguredKeyEncryptionKey _master = new("k1", RandomNumberGenerator.GetBytes(32));
    private readonly FakeTimeProvider _time = new(Start);
    private readonly Id<ITenant> _tenant = Id<ITenant>.New();
    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private IScopedFileStore Files => _services.GetRequiredService<IScopedFileStore>();
    private InMemoryAggregateStore Events => _services.GetRequiredService<InMemoryAggregateStore>();
    private InMemoryBlobStore Blobs => _services.GetRequiredService<InMemoryBlobStore>();
    private ScopedFileExpiry Expiry => _services.GetServices<IHostedService>().OfType<ScopedFileExpiry>().Single();

    private OperationContext Ada => As(Actor.User("ada"));
    private OperationContext Bob => As(Actor.User("bob"));

    private OperationContext As(Actor actor) => OperationContext.Start(actor, _tenant, _time);

    public ValueTask InitializeAsync()
    {
        _services = Services(static builder => Manuals(builder.UseInMemoryStore().UseInMemoryBlobStore().AddScopedFiles())).BuildServiceProvider();
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        _master.Dispose();
    }

    private static void Manuals(TarolBuilder builder)
        => builder.Services.KeepFiles<Machine, Machine.ManualWritten>(static (machine, e) => [new KeptFiles(Scope(machine), e.Pictures)]);

    private static string Scope(Id<Machine> machine) => $"machine/{machine}/manual";

    private ServiceCollection Services(Action<TarolBuilder> register)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton<IKeyStore>(new InMemoryKeyStore(_master, _time));
        var json = new JsonSerializerOptions(MachineJson.Default.Options);
        register(new TarolBuilder(services, json, new EventCodec(json).Add<Machine>()));
        return services;
    }

    private async Task<Id<IFile>> Upload(OperationContext context, string scope)
        => (await Files.Put(context, scope, new MemoryStream(Pictures.Jpeg), "image/jpeg", FileRules.Pictures, Ct)).GetValueOrThrow().File.Id;

    private async Task<Result> Save(Machine machine, OperationContext context)
    {
        var saved = await Events.Append(machine, machine.Version - machine.UncommittedChanges.Length, context, Option.None, Ct);
        if (saved.IsSuccess)
            AggregateChanges.Committed(machine);
        return saved.ToResult();
    }

    private async Task<bool> Opens(OperationContext context, string scope, Id<IFile> id)
    {
        if (!(await Files.Open(context, scope, id, Ct)).TryGetValue(out ScopedFile? file))
            return false;
        (await Samples.ReadAll(file.Content)).Length.ShouldBe((int)file.File.Length);
        return true;
    }

    private static string? Code(Result result) => result.TryGetValue(out Violation? refused) ? (refused as Error)?.Code : null;

    [Fact]
    public async Task Before_it_is_kept_only_its_uploader_Should_read_and_use_a_file()
    {
        var machine = Machine.Install();
        var scope = Scope(machine.Id);
        var id = await Upload(Ada, scope);

        (await Opens(Ada, scope, id)).ShouldBeTrue();
        (await Opens(Bob, scope, id)).ShouldBeFalse();
        (await Opens(As(Actor.Service("ada")), scope, id)).ShouldBeFalse();    // a service of the same name is somebody else
        (await Opens(As(Actor.Anonymous), scope, id)).ShouldBeFalse();
        (await Opens(As(Actor.System("assistant", "ada")), scope, id)).ShouldBeTrue();   // what acts for Ada sees what she sees
        (await Files.Usable(Ada, scope, [id], Ct)).ShouldHaveSingleItem().File.Id.ShouldBe(id);
        (await Files.Usable(Bob, scope, [id], Ct)).ShouldBeEmpty();
        (await Files.Delete(Bob, scope, id, Ct)).ShouldBeFalse();

        machine.Write("by Bob", id);
        Code(await Save(machine, Bob)).ShouldBe(FileErrors.NotUsableCode);
        Events.Recorded.ShouldBeEmpty();
        (await Opens(Bob, scope, id)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_kept_file_Should_be_everybody_s_who_is_let_into_the_scope_and_stay()
    {
        var machine = Machine.Install();
        var scope = Scope(machine.Id);
        var (kept, other) = (await Upload(Ada, scope), await Upload(Ada, scope));
        machine.Write("see", kept, kept);
        (await Save(machine, Ada)).IsSuccess.ShouldBeTrue();

        (await Opens(Bob, scope, kept)).ShouldBeTrue();
        (await Opens(Bob, scope, other)).ShouldBeFalse();
        (await Files.Open(Ada, scope, kept, Ct)).GetValueOrThrow().Kept.ShouldBeTrue();
        (await Files.Open(Ada, scope, other, Ct)).GetValueOrThrow().Kept.ShouldBeFalse();

        machine.Write("no picture any more");
        (await Save(machine, Bob)).IsSuccess.ShouldBeTrue();
        _time.Advance(TimeSpan.FromDays(400));
        (await Expiry.RunOnce(Ct)).ShouldBe(1);                                // the other one
        machine.Write("the old text again", kept);
        (await Save(machine, Bob)).IsSuccess.ShouldBeTrue();
        (await Opens(Bob, scope, kept)).ShouldBeTrue();
        Blobs.ScopedCount.ShouldBe(1);
    }

    [Fact]
    public async Task A_file_of_another_scope_or_tenant_Should_answer_like_one_that_does_not_exist()
    {
        var (machine, other) = (Machine.Install(), Machine.Install());
        var id = await Upload(Ada, Scope(machine.Id));
        machine.Write("see", id);
        (await Save(machine, Ada)).IsSuccess.ShouldBeTrue();

        (await Opens(Ada, Scope(other.Id), id)).ShouldBeFalse();
        (await Opens(Ada, Scope(other.Id), Id<IFile>.New())).ShouldBeFalse();
        (await Files.Usable(Ada, Scope(other.Id), [id], Ct)).ShouldBeEmpty();
        (await Files.Delete(Ada, Scope(other.Id), id, Ct)).ShouldBeFalse();
        (await Opens(OperationContext.Start(Actor.User("ada"), Id<ITenant>.New(), _time), Scope(machine.Id), id)).ShouldBeFalse();

        other.Write("a copied id", id);
        var refused = await Save(other, Ada);
        other = Machine.Install();
        other.Write("an invented id", Id<IFile>.New());
        (await Save(other, Ada)).ShouldBe(refused);                            // the same words, so the id tells nothing
        Code(refused).ShouldBe(FileErrors.NotUsableCode);
    }

    [Fact]
    public async Task One_file_that_can_not_be_used_Should_keep_none_of_them()
    {
        var machine = Machine.Install();
        var id = await Upload(Ada, Scope(machine.Id));
        machine.Write("two", id, Id<IFile>.New());
        Code(await Save(machine, Ada)).ShouldBe(FileErrors.NotUsableCode);
        (await Files.Open(Ada, Scope(machine.Id), id, Ct)).GetValueOrThrow().Kept.ShouldBeFalse();
    }

    [Fact]
    public async Task A_save_that_is_refused_for_another_reason_Should_keep_nothing()
    {
        var machine = Machine.Install();
        var id = await Upload(Ada, Scope(machine.Id));
        (await Save(machine, Ada)).IsSuccess.ShouldBeTrue();
        var stale = (await Events.Load(machine.Id, Ada, Ct)).GetValueOrThrow();
        machine.Write("first");
        (await Save(machine, Ada)).IsSuccess.ShouldBeTrue();
        stale.Write("second", id);
        (await Save(stale, Ada)).IsSuccess.ShouldBeFalse();
        (await Files.Open(Ada, Scope(machine.Id), id, Ct)).GetValueOrThrow().Kept.ShouldBeFalse();
    }

    [Fact]
    public async Task An_upload_never_kept_Should_go_after_seven_days_or_by_Delete()
    {
        var id = await Upload(Ada, "notes");
        _time.Advance(TimeSpan.FromDays(7));
        (await Expiry.RunOnce(Ct)).ShouldBe(0);
        _time.Advance(TimeSpan.FromSeconds(1));
        (await Expiry.RunOnce(Ct)).ShouldBe(1);
        (await Opens(Ada, "notes", id)).ShouldBeFalse();

        var second = await Upload(Ada, "notes");
        (await Files.Delete(Ada, "notes", second, Ct)).ShouldBeTrue();
        (await Opens(Ada, "notes", second)).ShouldBeFalse();
    }

    [Fact]
    public async Task The_host_Should_delete_expired_uploads_at_its_start_and_every_interval()
    {
        await using var provider = Services(static builder => Manuals(builder.UseInMemoryStore().UseInMemoryBlobStore().AddScopedFiles(static o
            => (o.Expiry, o.Interval, o.Batch) = (TimeSpan.FromHours(2), TimeSpan.FromMinutes(10), 1)))).BuildServiceProvider();
        var files = provider.GetRequiredService<IScopedFileStore>();
        var blobs = provider.GetRequiredService<InMemoryBlobStore>();
        for (var i = 0; i < 3; i++)
            _ = await files.Put(Ada, "notes", new MemoryStream(Samples.Jpeg()), null, FileRules.Photos, Ct);
        _time.Advance(TimeSpan.FromHours(3));
        _ = await files.Put(Ada, "notes", new MemoryStream(Samples.Jpeg()), null, FileRules.Photos, Ct);

        var expiry = provider.GetServices<IHostedService>().OfType<ScopedFileExpiry>().Single();
        await expiry.StartAsync(Ct);
        await Until(() => blobs.ScopedCount == 1);                             // three in batches of one
        for (var i = 0; i < 20 && blobs.ScopedCount == 1; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(10));
            await Task.Delay(50, Ct);
        }

        blobs.ScopedCount.ShouldBe(0);
        await expiry.StopAsync(Ct);
    }

    [Fact]
    public async Task A_failed_run_Should_not_stop_the_host_and_the_next_one_Should_delete()
    {
        var flaky = new FailsOnce();
        var registered = Services(static builder => Manuals(builder.UseInMemoryStore().UseInMemoryBlobStore().AddScopedFiles(static o
            => (o.Expiry, o.Interval) = (TimeSpan.FromHours(2), TimeSpan.FromMinutes(10)))));
        registered.AddSingleton<IScopedBlobStore>(flaky);
        await using var provider = registered.BuildServiceProvider();
        flaky.Blobs = provider.GetRequiredService<InMemoryBlobStore>();
        _ = await provider.GetRequiredService<IScopedFileStore>().Put(Ada, "notes", new MemoryStream(Samples.Jpeg()), null, FileRules.Photos, Ct);
        _time.Advance(TimeSpan.FromHours(3));

        var expiry = provider.GetServices<IHostedService>().OfType<ScopedFileExpiry>().Single();
        await expiry.StartAsync(Ct);
        await Until(() => flaky.Runs == 1);
        for (var i = 0; i < 20 && flaky.Blobs.ScopedCount == 1; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(10));
            await Task.Delay(50, Ct);
        }

        expiry.ExecuteTask!.IsFaulted.ShouldBeFalse();
        flaky.Runs.ShouldBeGreaterThan(1);
        flaky.Blobs.ScopedCount.ShouldBe(0);
        await expiry.StopAsync(Ct);
    }

    /// <summary>The in-memory store, whose first run of the expiry fails as if the database were down.</summary>
    private sealed class FailsOnce : IScopedBlobStore
    {
        private int _runs;

        public InMemoryBlobStore Blobs { get; set; } = null!;
        public int Runs => Volatile.Read(ref _runs);
        private IScopedBlobStore Inner => Blobs;

        public ValueTask Put(BlobInfo info, PictureSize? size, string scope, string uploader, Stream ciphertext, CancellationToken cancellationToken)
            => Inner.Put(info, size, scope, uploader, ciphertext, cancellationToken);

        public ValueTask<(StoredBlob Blob, PictureSize? Size, bool Kept)?> Open(Guid tenant, string scope, string uploader, Guid id, CancellationToken cancellationToken)
            => Inner.Open(tenant, scope, uploader, id, cancellationToken);

        public ValueTask<IReadOnlyList<(BlobInfo Info, PictureSize? Size)>> Find(Guid tenant, string scope, string uploader, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
            => Inner.Find(tenant, scope, uploader, ids, cancellationToken);

        public ValueTask<bool> Delete(Guid tenant, string scope, string uploader, Guid id, CancellationToken cancellationToken)
            => Inner.Delete(tenant, scope, uploader, id, cancellationToken);

        public ValueTask<int> DeleteUnkept(DateTimeOffset olderThan, int batch, CancellationToken cancellationToken)
            => Interlocked.Increment(ref _runs) == 1 ? throw new IOException("The database is down.") : Inner.DeleteUnkept(olderThan, batch, cancellationToken);

        public string? CannotKeep(IServiceProvider services) => Inner.CannotKeep(services);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
            await Task.Delay(25, Ct);
        done().ShouldBeTrue();
    }

    [Fact]
    public async Task An_anonymous_caller_Should_not_upload()
        => Code((await Files.Put(As(Actor.Anonymous), "notes", new MemoryStream(Pictures.Jpeg), null, FileRules.Pictures, Ct)).ToResult()).ShouldBe(FileErrors.NoUploaderCode);

    [Fact]
    public async Task The_camera_s_data_Should_be_gone_and_the_erased_tenant_s_files_unreadable()
    {
        var id = await Upload(Ada, "notes");
        var file = (await Files.Open(Ada, "notes", id, Ct)).GetValueOrThrow();
        (await Samples.ReadAll(file.Content)).AsSpan().IndexOf("Secret"u8).ShouldBe(-1);

        await _services.GetRequiredService<IKeyStore>().EraseTenant(_tenant.Value, Ct);
        (await Opens(Ada, "notes", id)).ShouldBeFalse();
        Code((await Files.Put(Ada, "notes", new MemoryStream(Pictures.Jpeg), null, FileRules.Pictures, Ct)).ToResult()).ShouldBe(FileErrors.TenantErasedCode);
    }

    [Fact]
    public async Task Usable_Should_answer_each_file_once_in_the_order_asked()
    {
        var (a, b) = (await Upload(Ada, "notes"), await Upload(Ada, "notes"));
        (await Files.Usable(Ada, "notes", [b, Id<IFile>.New(), a, b], Ct)).Select(static f => f.File.Id).ShouldBe([b, a]);
        (await Files.Usable(Ada, "notes", [], Ct)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("a\0b")]
    public async Task A_scope_Should_have_a_name(string scope)
        => await Should.ThrowAsync<ArgumentException>(async () => await Files.Open(Ada, scope, Id<IFile>.New(), Ct));

    [Fact]
    public async Task A_scope_Should_have_at_most_400_characters()
    {
        await Should.ThrowAsync<ArgumentException>(async () => await Files.Usable(Ada, new string('a', 401), [Id<IFile>.New()], Ct));
        (await Files.Usable(Ada, new string('a', 400), [Id<IFile>.New()], Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task The_file_store_without_scopes_Should_not_see_them()
    {
        await using var provider = Services(static builder => Manuals(builder.UseInMemoryStore().AddFiles().UseInMemoryBlobStore().AddScopedFiles())).BuildServiceProvider();
        var file = (await provider.GetRequiredService<IScopedFileStore>().Put(Ada, "notes", new MemoryStream(Pictures.Jpeg), null, FileRules.Pictures, Ct)).GetValueOrThrow().File;
        var plain = provider.GetRequiredService<IFileStore>();
        (await plain.Open(Ada, file, Ct)).IsNone.ShouldBeTrue();
        (await plain.Delete(Ada, file.Id, Ct)).ShouldBeFalse();
        provider.GetRequiredService<InMemoryBlobStore>().Count.ShouldBe(0);
    }

    [Fact]
    public async Task Modules_Should_say_what_they_keep_each_on_its_own_and_in_any_order()
    {
        // two modules, one before the host's call and one after it, and both name the same event: it holds two texts
        await using var provider = Services(static builder =>
        {
            Manuals(builder);
            builder.UseInMemoryStore().UseInMemoryBlobStore().AddScopedFiles();
            builder.Services.KeepFiles<Machine, Machine.ManualWritten>(static (_, e) => [new KeptFiles("drawings", e.Drawings), new KeptFiles("drawings", e.Drawings), new KeptFiles("plans", e.Plans)]);
            builder.Services.KeepFiles<Tool, Machine.ManualWritten>(static (_, _) => throw new InvalidOperationException("another aggregate's"));
        }).BuildServiceProvider();
        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StartAsync(Ct);
        var files = provider.GetRequiredService<IScopedFileStore>();
        var machine = Machine.Install();
        var picture = (await files.Put(Ada, Scope(machine.Id), new MemoryStream(Pictures.Jpeg), null, FileRules.Pictures, Ct)).GetValueOrThrow().File.Id;
        var drawing = (await files.Put(Ada, "drawings", new MemoryStream(Pictures.Png), null, FileRules.Pictures, Ct)).GetValueOrThrow().File.Id;
        var (first, last) = (await Plan(), await Plan());
        machine.Draw([picture], [drawing], [first]);
        machine.Draw([], [], [last]);                                          // every event of a commit counts
        (await provider.GetRequiredService<InMemoryAggregateStore>().Append(machine, 0, Ada, Option.None, Ct)).IsSuccess.ShouldBeTrue();

        (await files.Usable(Bob, Scope(machine.Id), [picture], Ct)).ShouldHaveSingleItem();
        (await files.Usable(Bob, "drawings", [drawing], Ct)).ShouldHaveSingleItem();
        (await files.Usable(Bob, "plans", [first, last], Ct)).Count.ShouldBe(2);
        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StopAsync(Ct);

        async Task<Id<IFile>> Plan() => (await files.Put(Ada, "plans", new MemoryStream(Pictures.Png), null, FileRules.Pictures, Ct)).GetValueOrThrow().File.Id;
    }

    [Theory]
    [InlineData("")]
    [InlineData("a\0b")]
    [InlineData(null)]                                                          // one character too many
    public async Task A_module_that_names_no_valid_scope_Should_fail_the_save(string? scope)
    {
        await using var provider = Services(builder =>
        {
            builder.UseInMemoryStore().UseInMemoryBlobStore().AddScopedFiles();
            builder.Services.KeepFiles<Machine, Machine.ManualWritten>((_, e) => [new KeptFiles(scope ?? new string('a', 401), e.Pictures)]);
        }).BuildServiceProvider();
        var events = provider.GetRequiredService<InMemoryAggregateStore>();
        var machine = Machine.Install();
        machine.Write("see", Id<IFile>.New());
        (await Should.ThrowAsync<ArgumentException>(async () => _ = await events.Append(machine, 0, Ada, Option.None, Ct))).ParamName.ShouldBe("scope");
        events.Recorded.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_picture_s_size_Should_be_stored_as_it_is_shown_and_come_with_every_answer()
    {
        var upright = (await Files.Put(Ada, "notes", new MemoryStream(Pictures.SimpleWebP), null, FileRules.Pictures, Ct)).GetValueOrThrow();
        var turned = (await Files.Put(Ada, "notes", new MemoryStream(Pictures.Jpeg), null, FileRules.Pictures, Ct)).GetValueOrThrow();
        var pdf = (await Files.Put(Ada, "notes", new MemoryStream(Samples.Pdf()), null, new FileRules { Types = [FileTypes.Pdf] }, Ct)).GetValueOrThrow();
        upright.Size.ShouldBe(new PictureSize(24, 16));
        turned.Size.ShouldBe(new PictureSize(16, 24));                         // the camera was held upright
        pdf.Size.ShouldBeNull();

        (await Files.Usable(Ada, "notes", [turned.File.Id, pdf.File.Id, upright.File.Id], Ct)).ShouldBe([turned, pdf, upright]);
        foreach (var stored in (StoredFile[])[upright, turned, pdf])
        {
            var opened = (await Files.Open(Ada, "notes", stored.File.Id, Ct)).GetValueOrThrow();
            await using (opened.Content)
                new StoredFile(opened.File, opened.Size).ShouldBe(stored);
        }
    }

    [Fact]
    public async Task A_picture_that_is_stored_as_it_came_Should_have_its_size_too()
    {
        (await Size(Pictures.Jpeg, FileTypes.Jpeg)).ShouldBe(new PictureSize(16, 24));
        (await Size([.. "GIF89a"u8, 0x2C, 1, 0xC8, 0, 0, 0, 0], FileTypes.Gif)).ShouldBe(new PictureSize(300, 200));
        (await Size([.. "GIF89a"u8, 0x2C, 1, 0xC8], FileTypes.Gif)).ShouldBeNull();   // too short to say it
        (await Size([.. "GIF89a"u8, 0, 0, 0xC8, 0], FileTypes.Gif)).ShouldBeNull();
        (await Size(Samples.Jpeg(), FileTypes.Jpeg)).ShouldBeNull();           // only looks like one: these rules let it in

        async Task<PictureSize?> Size(byte[] content, string type)
        {
            var stored = (await Files.Put(Ada, "notes", new MemoryStream(content), null, new FileRules { Types = [type] }, Ct)).GetValueOrThrow();
            stored.File.Length.ShouldBe(content.Length);
            return stored.Size;
        }
    }

    [Fact]
    public async Task A_host_whose_modules_keep_files_Should_not_start_without_a_store_for_them()
    {
        await using var forgotten = Services(static b =>
        {
            Manuals(b.UseInMemoryStore().UseInMemoryBlobStore());
            Manuals(b);
        }).BuildServiceProvider();
        var check = forgotten.GetServices<IHostedService>().ShouldHaveSingleItem();   // one for all modules
        (await Should.ThrowAsync<InvalidOperationException>(() => check.StartAsync(Ct))).Message.ShouldContain("call AddScopedFiles()");
        // a program that fills the store and starts no host
        (await Should.ThrowAsync<InvalidOperationException>(() => TarolStore.Prepare(forgotten, Ct))).Message.ShouldContain("call AddScopedFiles()");
        await using var noBlobs = Services(static b => Manuals(b.UseInMemoryStore().AddScopedFiles())).BuildServiceProvider();
        (await Should.ThrowAsync<InvalidOperationException>(() => TarolStore.Prepare(noBlobs, Ct))).Message.ShouldContain("UseInMemoryBlobStore()");
        await TarolStore.Prepare(_services, Ct);
    }

    [Fact]
    public async Task A_store_whose_files_nobody_keeps_Should_stop_the_start()
    {
        await using var provider = Services(static b => b.UseInMemoryStore().UseInMemoryBlobStore().AddScopedFiles()).BuildServiceProvider();
        var expiry = provider.GetServices<IHostedService>().OfType<ScopedFileExpiry>().Single();
        (await Should.ThrowAsync<InvalidOperationException>(() => expiry.StartAsync(Ct))).Message.ShouldContain("KeepFiles");
    }

    [Fact]
    public void Wrong_registrations_Should_be_refused()
    {
        Should.Throw<InvalidOperationException>(() => Services(static b => b.AddScopedFiles(static o => o.Expiry = TimeSpan.Zero))).Message.ShouldContain("Expiry");
        Should.Throw<InvalidOperationException>(() => Services(static b => b.AddScopedFiles().AddScopedFiles())).Message.ShouldContain("services.KeepFiles");
    }

    [Fact]
    public async Task Without_the_store_whose_commit_keeps_files_the_host_Should_not_start()
    {
        await using var noEvents = Services(static b => Manuals(b.UseInMemoryBlobStore().AddScopedFiles())).BuildServiceProvider();
        (await Should.ThrowAsync<InvalidOperationException>(() => noEvents.GetServices<IHostedService>().OfType<ScopedFileExpiry>().Single().StartAsync(Ct)))
            .Message.ShouldContain("UseInMemoryStore()");
        await using var noBlobs = Services(static b => Manuals(b.UseInMemoryStore().AddScopedFiles())).BuildServiceProvider();
        Should.Throw<InvalidOperationException>(() => noBlobs.GetRequiredService<IScopedFileStore>()).Message.ShouldContain("UseInMemoryBlobStore()");
    }
}
