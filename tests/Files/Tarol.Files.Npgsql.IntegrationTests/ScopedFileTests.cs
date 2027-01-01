using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Files.Npgsql.IntegrationTests;

/// <summary>Files with a scope in PostgreSQL: the mark is part of the append's transaction, and the tables come beside the old ones.</summary>
[Trait("Category", "Integration")]
public sealed class ScopedFileTests(Postgres postgres) : IAsyncLifetime
{
    private const string Gallery = "gallery";
    private static readonly DateTimeOffset Start = new(2027, 1, 1, 9, 0, 0, TimeSpan.Zero);
    private readonly ConfiguredKeyEncryptionKey _master = new("k1", RandomNumberGenerator.GetBytes(32));
    private readonly FakeTimeProvider _time = new(Start);
    private readonly string _schema = postgres.Schema();
    private readonly Id<ITenant> _tenant = Id<ITenant>.New();
    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private IScopedFileStore Files => _services.GetRequiredService<IScopedFileStore>();
    private NpgsqlAggregateStore Events => _services.GetRequiredService<NpgsqlAggregateStore>();
    private NpgsqlBlobStore Blobs => _services.GetRequiredService<NpgsqlBlobStore>();
    private OperationContext Ada => OperationContext.Start(Actor.User("ada"), _tenant, _time);
    private OperationContext Bob => OperationContext.Start(Actor.User("bob"), _tenant, _time);

    public async ValueTask InitializeAsync()
    {
        _services = Services(static builder => builder.UseNpgsqlBlobStore());
        await TarolStore.Prepare(_services, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        _master.Dispose();
    }

    private ServiceProvider Services(Action<TarolBuilder> blobs, bool npgsql = true, Action<IServiceCollection>? module = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_time);
        services.AddSingleton(postgres.DataSource);
        services.AddSingleton<IKeyStore>(new InMemoryKeyStore(_master, _time));
        var json = new JsonSerializerOptions(SweepJson.Default.Options);
        var builder = new TarolBuilder(services, json, new EventCodec(json).Add<Bike>().Add<Ledger>());
        if (npgsql)
            builder.UseNpgsqlStore(static p => p.GetRequiredService<NpgsqlDataSource>(), new NpgsqlStoreOptions { Schema = _schema });
        else
            builder.UseInMemoryStore();
        module?.Invoke(services);
        blobs(builder);
        builder.AddScopedFiles();
        services.KeepFiles<Bike, Bike.Kept>(static (_, e) => [new KeptFiles(Gallery, [e.Photo.Id])]);
        return services.BuildServiceProvider();
    }

    private async Task<FileRef> Upload(OperationContext context, string scope = Gallery, int length = 300)
    {
        var bytes = RandomNumberGenerator.GetBytes(length);
        new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.CopyTo(bytes, 0);
        return (await Files.Put(context, scope, new MemoryStream(bytes), null, FileRules.Photos, Ct)).GetValueOrThrow().File;
    }

    private async Task<Result> Save(Bike bike, OperationContext context)
    {
        var saved = await Events.Append(bike, bike.Version - bike.UncommittedChanges.Length, context, Option.None, Ct);
        if (saved.IsSuccess)
            AggregateChanges.Committed(bike);
        return saved.ToResult();
    }

    private static Bike With(params FileRef[] photos)
    {
        var bike = Bike.Of(Id<Bike>.New());
        foreach (var photo in photos)
            bike.Keep(photo).IsSuccess.ShouldBeTrue();
        return bike;
    }

    private async Task<bool?> Kept(OperationContext context, FileRef file, string scope = Gallery)
    {
        if (!(await Files.Open(context, scope, file.Id, Ct)).TryGetValue(out ScopedFile? found))
            return null;
        await using (found.Content)
        {
            using var copy = new MemoryStream();
            await found.Content.CopyToAsync(copy, Ct);
            Convert.ToHexStringLower(SHA256.HashData(copy.ToArray())).ShouldBe(file.Sha256);
        }

        found.File.ShouldBe(file);
        return found.Kept;
    }

    private static string? Code(Result result) => result.TryGetValue(out Violation? refused) ? (refused as Error)?.Code : null;

    private ValueTask<int> Expire(TimeSpan age) => ((IScopedBlobStore)Blobs).DeleteUnkept(_time.GetUtcNow() - age, 1000, Ct);

    [Fact]
    public async Task A_file_Should_be_its_uploader_s_until_an_event_keeps_it()
    {
        var file = await Upload(Ada, length: NpgsqlBlobStore.ChunkSize + 1000);   // two rows of content
        (await Kept(Ada, file)).ShouldBe(false);
        (await Kept(Bob, file)).ShouldBeNull();
        (await Kept(Ada, file, "another scope")).ShouldBeNull();
        (await Files.Usable(Bob, Gallery, [file.Id], Ct)).ShouldBeEmpty();
        Code(await Save(With(file), Bob)).ShouldBe(FileErrors.NotUsableCode);
        (await postgres.Scalar($"SELECT count(*) FROM {_schema}.events")).ShouldBe(0L);

        (await Save(With(file), Ada)).IsSuccess.ShouldBeTrue();
        (await Kept(Bob, file)).ShouldBe(true);
        (await Kept(Bob, file, "another scope")).ShouldBeNull();
        (await Files.Usable(Bob, Gallery, [Id<IFile>.New(), file.Id, file.Id], Ct)).ShouldBe([new StoredFile(file, null)]);
        (await Save(With(file), Bob)).IsSuccess.ShouldBeTrue();
        (await Files.Delete(Bob, "another scope", file.Id, Ct)).ShouldBeFalse();
        (await Files.Delete(Bob, Gallery, file.Id, Ct)).ShouldBeTrue();
        (await postgres.Scalar($"SELECT count(*) FROM {_schema}.scoped_file_chunks")).ShouldBe(0L);
    }

    [Fact]
    public async Task A_picture_s_size_Should_be_stored_with_it()
    {
        // 300 × 200 pixels, with the camera's word that it was held upright (turning 6)
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE1, 0, 34, .. "Exif\0\0MM"u8, 0, 42, 0, 0, 0, 8, 0, 1, 1, 0x12, 0, 3, 0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0,
            .. Convert.FromHexString("FFC0000B0800C8012C01011100FFDA0008010100003F00D2FFD9")];
        var picture = (await Files.Put(Ada, Gallery, new MemoryStream(jpeg), null, FileRules.Pictures, Ct)).GetValueOrThrow();
        var other = (await Files.Put(Ada, Gallery, new MemoryStream("%PDF-1.7\n"u8.ToArray()), null, new FileRules { Types = [FileTypes.Pdf] }, Ct)).GetValueOrThrow();
        picture.Size.ShouldBe(new PictureSize(200, 300));
        other.Size.ShouldBeNull();

        (await Files.Usable(Ada, Gallery, [other.File.Id, picture.File.Id], Ct)).ShouldBe([other, picture]);
        foreach (var stored in (StoredFile[])[picture, other])
        {
            var opened = (await Files.Open(Ada, Gallery, stored.File.Id, Ct)).GetValueOrThrow();
            await using (opened.Content)
                new StoredFile(opened.File, opened.Size).ShouldBe(stored);
        }
    }

    [Fact]
    public async Task Modules_that_name_the_same_event_Should_both_count()
    {
        // the gallery is named by two modules, the album by one: the same file and another one
        FileRef? album = null;
        await using var services = Services(static builder => builder.UseNpgsqlBlobStore(), module: services => services
            .KeepFiles<Bike, Bike.Kept>(static (_, e) => [new KeptFiles(Gallery, [e.Photo.Id, e.Photo.Id])])
            .KeepFiles<Bike, Bike.Kept>((_, _) => album is null ? [] : [new KeptFiles("album", [album.Id])]));
        var events = services.GetRequiredService<NpgsqlAggregateStore>();
        var (first, second) = (await Upload(Ada), await Upload(Ada, "album"));

        album = first;                                                         // not of this scope: refused, and nothing is kept
        var refused = With(first);
        Code((await events.Append(refused, 0, Ada, Option.None, Ct)).ToResult()).ShouldBe(FileErrors.NotUsableCode);
        (await Kept(Ada, first)).ShouldBe(false);

        album = second;
        (await events.Append(With(first), 0, Ada, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        (await Kept(Bob, first)).ShouldBe(true);
        (await Kept(Bob, second, "album")).ShouldBe(true);
    }

    [Fact]
    public async Task Another_tenant_Should_not_read_use_keep_or_delete_a_file()
    {
        // the same scope name and the same user id; somebody there knows both file ids
        var there = OperationContext.Start(Actor.User("ada"), Id<ITenant>.New(), _time);
        var (kept, uploaded) = (await Upload(Ada), await Upload(Ada));
        (await Save(With(kept), Ada)).IsSuccess.ShouldBeTrue();

        foreach (var file in (FileRef[])[kept, uploaded])
        {
            (await Kept(there, file)).ShouldBeNull();
            (await Files.Usable(there, Gallery, [file.Id], Ct)).ShouldBeEmpty();
            (await Files.Delete(there, Gallery, file.Id, Ct)).ShouldBeFalse();
            Code(await Save(With(file), there)).ShouldBe(FileErrors.NotUsableCode);
        }

        (await Kept(Ada, kept)).ShouldBe(true);
        (await Kept(Ada, uploaded)).ShouldBe(false);
    }

    [Fact]
    public async Task The_mark_and_the_event_Should_be_committed_together_or_not_at_all()
    {
        var (first, second) = (await Upload(Ada), await Upload(Ada));
        var bike = With(first, new FileRef(Id<IFile>.New(), FileTypes.Jpeg, 1, "00"));
        Code(await Save(bike, Ada)).ShouldBe(FileErrors.NotUsableCode);           // one of two can't be used
        (await Kept(Ada, first)).ShouldBe(false);

        bike = With(first);
        (await Save(bike, Ada)).IsSuccess.ShouldBeTrue();
        var stale = (await Events.Load(bike.Id, Ada, Ct)).GetValueOrThrow();
        bike.Keep(first).IsSuccess.ShouldBeTrue();
        (await Save(bike, Ada)).IsSuccess.ShouldBeTrue();
        stale.Keep(second).IsSuccess.ShouldBeTrue();
        (await Save(stale, Ada)).IsSuccess.ShouldBeFalse();                       // lost the race for the stream
        (await Kept(Ada, second)).ShouldBe(false);

        // the same transaction: the row's last writer is the event's
        (await postgres.Scalar($"SELECT count(DISTINCT f.xmin::text) FROM {_schema}.scoped_files f JOIN {_schema}.events e ON e.xmin = f.xmin WHERE f.kept_at IS NOT NULL")).ShouldBe(1L);
    }

    [Fact]
    public async Task Time_Should_delete_uploads_never_kept_and_never_a_kept_one()
    {
        var (kept, left) = (await Upload(Ada), await Upload(Ada));
        (await Save(With(kept), Ada)).IsSuccess.ShouldBeTrue();
        _time.Advance(TimeSpan.FromDays(8));
        var young = await Upload(Ada);
        (await Expire(TimeSpan.FromDays(7))).ShouldBe(1);
        (await Kept(Ada, left)).ShouldBeNull();
        (await Kept(Ada, kept)).ShouldBe(true);
        (await Kept(Ada, young)).ShouldBe(false);
        Code(await Save(With(left), Ada)).ShouldBe(FileErrors.NotUsableCode);     // expired before the save: said, not kept without its content
    }

    [Fact]
    public async Task A_file_being_kept_right_now_Should_not_be_deleted_under_the_save()
    {
        var file = await Upload(Ada);
        _time.Advance(TimeSpan.FromDays(8));
        await using (var connection = await postgres.DataSource.OpenConnectionAsync(Ct))
        await using (var saving = await connection.BeginTransactionAsync(Ct))
        {
            (await Blobs.Keep(saving, _tenant.Value, "User:ada", Gallery, [file.Id.Value], _time.GetUtcNow(), Ct)).ShouldBeTrue();
            (await Expire(TimeSpan.FromDays(7))).ShouldBe(0);                     // and it doesn't wait for the save either
            await saving.CommitAsync(Ct);
        }

        (await Expire(TimeSpan.FromDays(7))).ShouldBe(0);
        (await Kept(Bob, file)).ShouldBe(true);
    }

    [Fact]
    public async Task A_save_that_meets_a_deletion_Should_wait_and_be_refused()
    {
        var file = await Upload(Ada);
        Task<Result> save;
        await using (var connection = await postgres.DataSource.OpenConnectionAsync(Ct))
        await using (var deleting = await connection.BeginTransactionAsync(Ct))
        {
            await using (var delete = new NpgsqlCommand($"DELETE FROM {_schema}.scoped_files", connection, deleting))
                (await delete.ExecuteNonQueryAsync(Ct)).ShouldBe(1);
            save = Save(With(file), Ada);
            (await Task.WhenAny(save, Task.Delay(300, Ct))).ShouldNotBe(save);
            await deleting.CommitAsync(Ct);
        }

        Code(await save).ShouldBe(FileErrors.NotUsableCode);
        (await postgres.Scalar($"SELECT count(*) FROM {_schema}.events")).ShouldBe(0L);
    }

    [Fact]
    public async Task Many_saves_of_the_same_files_at_once_Should_all_succeed()
    {
        var files = new List<FileRef>();
        for (var i = 0; i < 8; i++)
            files.Add(await Upload(Ada));
        var saves = Enumerable.Range(0, 40).Select(i => Task.Run(() => Save(With([.. i % 2 == 0 ? files : files.AsEnumerable().Reverse()]), Ada), Ct));
        foreach (var saved in await Task.WhenAll(saves))
            saved.IsSuccess.ShouldBeTrue();
        foreach (var file in files)
            (await Kept(Bob, file)).ShouldBe(true);
    }

    [Fact]
    public async Task The_sweep_of_files_without_a_scope_Should_not_touch_them()
    {
        var file = await Upload(Ada);
        (await Save(With(file), Ada)).IsSuccess.ShouldBeTrue();
        _time.Advance(TimeSpan.FromDays(3));
        var plain = new FileStore(Blobs, _services.GetRequiredService<IKeyStore>(), _time);
        var left = (await plain.Put(Ada, new MemoryStream("%PDF-1.7\n"u8.ToArray()), null, new FileRules { Types = [FileTypes.Pdf] }, Ct)).GetValueOrThrow();
        _time.Advance(TimeSpan.FromDays(3));
        (await Blobs.Sweep(_schema, _time.GetUtcNow() - TimeSpan.FromDays(1), 1000, [], Ct)).ShouldBe(1);
        (await plain.Open(Ada, left, Ct)).IsNone.ShouldBeTrue();
        (await plain.Open(Ada, file, Ct)).IsNone.ShouldBeTrue();                 // and the store without scopes does not see them
        (await Kept(Ada, file)).ShouldBe(true);
    }

    [Fact]
    public async Task Erasing_a_tenant_Should_delete_its_files()
    {
        var file = await Upload(Ada);
        (await Save(With(file), Ada)).IsSuccess.ShouldBeTrue();
        _ = await Upload(Ada);
        (await Blobs.ForgetTenant(Guid.NewGuid(), Ct)).ShouldBe(0);
        (await Blobs.ForgetTenant(_tenant.Value, Ct)).ShouldBe(2);
        (await Kept(Ada, file)).ShouldBeNull();
    }

    /// <summary>The tables of 0.8.0, and a file in them whose id is the tenant's.</summary>
    private Task EarlierVersion(string schema, Guid tenant) => postgres.Execute($"""
        CREATE SCHEMA {schema};
        CREATE TABLE {schema}.files (tenant uuid NOT NULL, id uuid NOT NULL, content_type text NOT NULL, length bigint NOT NULL, sha256 text NOT NULL,
            sealed_key text NOT NULL, created_at timestamptz NOT NULL, chunks integer NULL, stored_bytes bigint NULL, PRIMARY KEY (tenant, id));
        CREATE TABLE {schema}.file_chunks (tenant uuid NOT NULL, id uuid NOT NULL, index integer NOT NULL, bytes bytea NOT NULL, PRIMARY KEY (tenant, id, index),
            FOREIGN KEY (tenant, id) REFERENCES {schema}.files (tenant, id) ON DELETE CASCADE);
        INSERT INTO {schema}.files VALUES ('{tenant}', '{tenant}', 'image/png', 1, 'aa', 'k', now(), 1, 3);
        INSERT INTO {schema}.file_chunks VALUES ('{tenant}', '{tenant}', 0, 'abc');
        """);

    [Fact]
    public async Task An_application_that_makes_its_tables_itself_and_has_no_scopes_Should_work_as_before()
    {
        var schema = postgres.Schema();
        var (gone, stays) = (Guid.NewGuid(), Guid.NewGuid());
        await EarlierVersion(schema, gone);
        await postgres.Execute($"INSERT INTO {schema}.files VALUES ('{stays}', '{stays}', 'image/png', 1, 'aa', 'k', now(), 0, 0)");
        var registered = new ServiceCollection();
        registered.AddSingleton<TimeProvider>(_time);
        registered.AddSingleton(postgres.DataSource);
        registered.AddSingleton<IKeyStore>(new InMemoryKeyStore(_master, _time));
        var json = new JsonSerializerOptions(SweepJson.Default.Options);
        new TarolBuilder(registered, json, new EventCodec(json).Add<Bike>().Add<Ledger>())
            .UseNpgsqlStore(static p => p.GetRequiredService<NpgsqlDataSource>(), new NpgsqlStoreOptions { Schema = _schema })
            .AddFiles().UseNpgsqlBlobStore(schema, ensureSchema: false);
        await using var services = registered.BuildServiceProvider();

        var files = services.GetRequiredService<IFileStore>();
        var context = OperationContext.Start(Actor.User("ada"), Id<ITenant>.From(gone), _time);
        var photo = (await files.Put(context, new MemoryStream("%PDF-1.7\n"u8.ToArray()), null, new FileRules { Types = [FileTypes.Pdf] }, Ct)).GetValueOrThrow();
        (await files.Open(context, photo, Ct)).IsSome.ShouldBeTrue();
        // names no file with a scope
        (await services.GetRequiredService<NpgsqlAggregateStore>().Append(With(photo), 0, context, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        foreach (var participant in services.GetServices<ErasureParticipant>())
            await participant.ForgetTenant(gone, Ct);

        (await postgres.Scalar($"SELECT string_agg(tenant::text, ' ') FROM {schema}.files")).ShouldBe(stays.ToString());
        (await postgres.Scalar($"SELECT count(*) FROM {schema}.file_chunks")).ShouldBe(0L);
        (await postgres.Scalar($"SELECT to_regclass('{schema}.scoped_files') IS NULL")).ShouldBe(true);
    }

    [Fact]
    public async Task A_database_of_an_earlier_version_Should_be_upgraded_by_the_first_start()
    {
        var schema = postgres.Schema();
        var tenant = Guid.NewGuid();
        await EarlierVersion(schema, tenant);
        // instances that start together
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => new NpgsqlBlobStore(postgres.DataSource, schema).Prepare(Ct), Ct)));

        var store = new NpgsqlBlobStore(postgres.DataSource, schema);
        var old = (await store.Open(tenant, tenant, Ct)).ShouldNotBeNull();
        using (var reader = new StreamReader(old.Ciphertext))
            (await reader.ReadToEndAsync(Ct)).ShouldBe("abc");
        (await postgres.Scalar($"SELECT count(*) FROM {schema}.scoped_files")).ShouldBe(0L);
        (await postgres.Scalar($"SELECT string_agg(column_name, ' ' ORDER BY ordinal_position) FROM information_schema.columns WHERE table_schema = '{schema}' AND table_name = 'files'"))
            .ShouldBe("tenant id content_type length sha256 sealed_key created_at chunks stored_bytes");   // what an earlier version writes still fits
    }

    [Fact]
    public async Task Files_in_another_database_than_the_events_Should_fail_loudly()
    {
        var name = $"files_{Guid.NewGuid():N}";
        await postgres.Execute($"CREATE DATABASE {name}");
        await using var elsewhere = new NpgsqlSlimDataSourceBuilder(new NpgsqlConnectionStringBuilder(postgres.ConnectionString) { Database = name }.ConnectionString).Build();
        await using var services = Services(builder => builder.UseNpgsqlBlobStore("files", _ => elsewhere));
        var files = services.GetRequiredService<IScopedFileStore>();
        var file = (await files.Put(Ada, Gallery, new MemoryStream("%PDF-1.7\n"u8.ToArray()), null, new FileRules { Types = [FileTypes.Pdf] }, Ct)).GetValueOrThrow().File;
        (await Should.ThrowAsync<InvalidOperationException>(async () => _ = await services.GetRequiredService<NpgsqlAggregateStore>().Append(With(file), 0, Ada, Option.None, Ct)))
            .Message.ShouldContain("must use its database");
    }

    [Fact]
    public async Task With_events_in_memory_the_host_Should_not_start()
    {
        await using var services = Services(static builder => builder.UseNpgsqlBlobStore(), npgsql: false);
        var expiry = services.GetServices<IHostedService>().Single(static s => s.GetType().Name == "ScopedFileExpiry");
        (await Should.ThrowAsync<InvalidOperationException>(() => expiry.StartAsync(Ct))).Message.ShouldContain("UseNpgsqlStore");
    }
}
