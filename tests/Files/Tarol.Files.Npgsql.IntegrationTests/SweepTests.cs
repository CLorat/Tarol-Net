using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using Tarol.Primitives;
using Tarol.StronglyTypedId;

namespace Tarol.Files.Npgsql.IntegrationTests;

/// <summary>FI-E: the sweep deletes files no current state refers to (files.md D3, option 1).</summary>
[Trait("Category", "Integration")]
public sealed class SweepTests(Postgres postgres) : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);
    private static readonly FileRules Photos = new() { Types = [FileTypes.Jpeg] };
    private readonly ConfiguredKeyEncryptionKey _master = new("k1", RandomNumberGenerator.GetBytes(32));
    private readonly FakeTimeProvider _time = new(Start);
    private readonly string _schema = postgres.Schema();
    private readonly EventCodec _codec = new EventCodec(SweepJson.Default.Options).Add<Bike>().Add<Ledger>();
    private NpgsqlAggregateStore _events = null!;
    private NpgsqlBlobStore _blobs = null!;
    private FileStore _files = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _events = new NpgsqlAggregateStore(postgres.DataSource, _codec, _time, new NpgsqlStoreOptions { Schema = _schema });
        await _events.EnsureSchema(Ct);
        _blobs = new NpgsqlBlobStore(postgres.DataSource, _schema);
        _files = new FileStore(_blobs, new InMemoryKeyStore(_master, _time), _time);
    }

    public ValueTask DisposeAsync()
    {
        _master.Dispose();
        return ValueTask.CompletedTask;
    }

    private OperationContext Tenant() => OperationContext.Start(Actor.User("ada"), Id<ITenant>.New(), _time);

    private static Guid TenantOf(OperationContext context) => context.Tenant.GetValueOrThrow().Value;

    private async Task<FileRef> Photo(OperationContext context)
    {
        var bytes = RandomNumberGenerator.GetBytes(300);
        new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.CopyTo(bytes, 0);
        return (await _files.Put(context, new MemoryStream(bytes), null, Photos, Ct)).GetValueOrThrow();
    }

    private async Task Commit<T>(T aggregate, long expected, OperationContext context)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        (await _events.Append(aggregate, expected, context, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        AggregateChanges.Committed(aggregate);
    }

    private async Task<bool> Exists(OperationContext context, FileRef file)
        => await _blobs.Open(TenantOf(context), file.Id.Value, Ct) is { } blob && await Dispose(blob);

    private static async Task<bool> Dispose(StoredBlob blob)
    {
        await blob.Ciphertext.DisposeAsync();
        return true;
    }

    private ValueTask<int> Sweep(params string[] withoutFiles) => _blobs.Sweep(_schema, _time.GetUtcNow() - TimeSpan.FromDays(1), 1000, withoutFiles, Ct);

    [Fact]
    public async Task The_sweep_Should_delete_replaced_cleared_and_never_committed_files_past_the_grace_only()
    {
        var context = Tenant();
        var first = await Photo(context);
        var bike = Bike.Register(first);
        await Commit(bike, 0, context);
        var second = await Photo(context);
        var kept = await Photo(context);
        bike.SetPhoto(second).IsSuccess.ShouldBeTrue();                        // first is replaced
        bike.Keep(kept).IsSuccess.ShouldBeTrue();                              // in a list: still referenced
        var nested = await Photo(context);
        bike.Describe(new Sheet("Spec", new Sheet.Pages(nested, 2))).IsSuccess.ShouldBeTrue();   // two records down
        await Commit(bike, 1, context);
        var cleared = Bike.Register(await Photo(context));
        await Commit(cleared, 0, context);
        var gone = cleared.Photo!;
        cleared.SetPhoto(null).IsSuccess.ShouldBeTrue();
        await Commit(cleared, 1, context);
        var orphan = await Photo(context);                                     // uploaded, its change never committed

        (await Sweep()).ShouldBe(0);                                           // all younger than a day
        _time.Advance(TimeSpan.FromDays(1) + TimeSpan.FromSeconds(1));
        var fresh = await Photo(context);                                      // uploaded now: within the grace

        (await Sweep()).ShouldBe(3);

        (await Exists(context, first)).ShouldBeFalse();
        (await Exists(context, gone)).ShouldBeFalse();
        (await Exists(context, orphan)).ShouldBeFalse();
        (await Exists(context, second)).ShouldBeTrue();
        (await Exists(context, kept)).ShouldBeTrue();
        (await Exists(context, nested)).ShouldBeTrue();
        (await Exists(context, fresh)).ShouldBeTrue();
    }

    [Fact]
    public async Task A_reference_in_another_tenants_state_Should_not_keep_a_file()
    {
        var a = Tenant();
        var b = Tenant();
        var photo = await Photo(a);
        await Commit(Bike.Register(photo), 0, a);
        var other = await Photo(b);
        _time.Advance(TimeSpan.FromDays(2));

        (await Sweep()).ShouldBe(1);

        (await Exists(a, photo)).ShouldBeTrue();
        (await Exists(b, other)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_stream_without_a_stored_state_Should_keep_every_file_of_its_tenant_unless_declared_without_files()
    {
        var context = Tenant();
        await Commit(Ledger.Open(), 0, context);
        var orphan = await Photo(context);
        _time.Advance(TimeSpan.FromDays(2));
        var ledger = _codec.StreamTypeOf<Ledger>();

        (await Sweep()).ShouldBe(0);
        (await _blobs.SweepBlockers(_schema, [], Ct)).ShouldBe([(TenantOf(context), ledger)]);
        (await Exists(context, orphan)).ShouldBeTrue();

        (await Sweep(ledger)).ShouldBe(1);
        (await _blobs.SweepBlockers(_schema, [ledger], Ct)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_state_that_is_not_a_json_object_Should_keep_every_file_of_its_tenant()
    {
        var context = Tenant();
        var orphan = await Photo(context);
        await postgres.Execute($"""
            INSERT INTO {_schema}.streams (tenant, type, id, version, schema, state, updated_at)
            VALUES ('{TenantOf(context)}', 'Odd', '{Guid.CreateVersion7()}', 1, 1, '"tdp1.sealed"', now())
            """);
        _time.Advance(TimeSpan.FromDays(2));

        (await Sweep()).ShouldBe(0);
        (await Exists(context, orphan)).ShouldBeTrue();
    }

    private sealed class OtherPicture(FileRef picture) : IEventUpcaster
    {
        public EventType From => new("poster.printed", 1);
        public EventType Into => new("poster.printed", 2);
        public void Upcast(JsonObject payload) => payload["picture"] = JsonSerializer.SerializeToNode(picture, SweepJson.Default.Options);
    }

    [Fact]
    public async Task A_state_of_another_version_of_the_model_Should_keep_every_file_of_its_tenant_until_it_is_rebuilt()
    {
        var context = Tenant();
        var old = await Photo(context);
        var upcast = await Photo(context);                                     // only the upcast names it
        _codec.Add<Poster>().Upcast<Poster>(new OtherPicture(upcast));
        var poster = Poster.Print(old);
        await Commit(poster, 0, context);
        // what the application wrote before the event had a version 2: the event, and a state with the old file
        await postgres.Execute($"UPDATE {_schema}.events SET alias_version = 1; UPDATE {_schema}.streams SET schema = schema - 1");
        var other = Tenant();
        var orphan = await Photo(other);
        _time.Advance(TimeSpan.FromDays(2));
        var (type, schemas) = (_codec.StreamTypeOf<Poster>(), _codec.StateSchemas);
        var sweeper = new NpgsqlFileSweeper(_blobs, _schema, new NpgsqlFileSweepOptions(), _codec, _time, null);

        (await _events.Load(poster.Id, context, Ct)).GetValueOrThrow().Picture.ShouldBe(upcast);
        (await _blobs.SweepBlockers(_schema, [], schemas, Ct)).ShouldBe([(TenantOf(context), type)]);
        (await sweeper.RunOnce([], Ct)).ShouldBe(1);
        (await Exists(other, orphan)).ShouldBeFalse();
        (await Exists(context, upcast)).ShouldBeTrue();
        (await Exists(context, old)).ShouldBeTrue();

        (await _events.RebuildStates<Poster>(Ct)).ShouldBe(1);
        (await _blobs.SweepBlockers(_schema, [], schemas, Ct)).ShouldBeEmpty();
        (await sweeper.RunOnce([], Ct)).ShouldBe(1);
        (await Exists(context, upcast)).ShouldBeTrue();
        (await Exists(context, old)).ShouldBeFalse();
    }

    [Fact]
    public async Task A_stale_state_of_a_type_without_files_Should_not_stop_the_sweep()
    {
        var context = Tenant();
        await Commit(Bike.Register(await Photo(context)), 0, context);
        await postgres.Execute($"UPDATE {_schema}.streams SET schema = schema - 1 WHERE tenant = '{TenantOf(context)}'");
        await Photo(context);
        _time.Advance(TimeSpan.FromDays(2));
        var (older, bike) = (_time.GetUtcNow() - TimeSpan.FromDays(1), _codec.StreamTypeOf<Bike>());

        (await _blobs.Sweep(_schema, older, 1000, [], _codec.StateSchemas, Ct)).ShouldBe(0);
        (await _blobs.SweepBlockers(_schema, [bike], _codec.StateSchemas, Ct)).ShouldBeEmpty();
        (await _blobs.Sweep(_schema, older, 1000, [bike], _codec.StateSchemas, Ct)).ShouldBe(1);   // the file its state names stays
    }

    [Fact]
    public async Task The_stored_state_Should_name_the_file_as_the_sweep_reads_it()
    {
        var context = Tenant();
        var photo = await Photo(context);
        var bike = Bike.Register(photo);
        await Commit(bike, 0, context);

        var state = (string)(await postgres.Scalar($"SELECT state::text FROM {_schema}.streams WHERE id = '{bike.Id.Value}'"))!;

        JsonElement.Parse(state).GetProperty("photo").GetProperty("id").GetString().ShouldBe(photo.Id.Value.ToString());
    }

    [Fact]
    public async Task A_run_Should_repeat_its_batches_until_nothing_is_left()
    {
        var context = Tenant();
        for (var i = 0; i < 5; i++)
            await Photo(context);
        _time.Advance(TimeSpan.FromDays(2));
        var sweeper = new NpgsqlFileSweeper(_blobs, _schema, new NpgsqlFileSweepOptions { Batch = 2 }, _codec, _time, null);

        (await sweeper.RunOnce([], Ct)).ShouldBe(5);

        (await postgres.Scalar($"SELECT count(*) FROM {_schema}.files WHERE tenant = '{TenantOf(context)}'")).ShouldBe(0L);
    }

    [Fact]
    public async Task SweepNpgsqlFiles_Should_register_the_sweeper_and_check_its_options_and_dependencies()
    {
        var services = new ServiceCollection();
        services.AddSingleton(postgres.DataSource);
        var json = new JsonSerializerOptions(SweepJson.Default.Options);
        var builder = new TarolBuilder(services, json, new EventCodec(json));
        Should.Throw<InvalidOperationException>(() => builder.SweepNpgsqlFiles(o => o.Batch = 0));

        builder.UseNpgsqlBlobStore(_schema).SweepNpgsqlFiles();
        await using var provider = services.BuildServiceProvider();

        Should.Throw<InvalidOperationException>(() => provider.GetServices<IHostedService>().ToList()).Message.ShouldContain("UseNpgsqlStore");
    }
}
