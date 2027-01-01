using System.Security.Cryptography;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.StronglyTypedId;

namespace Tarol.Files.Npgsql.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class NpgsqlBlobStoreTests(Postgres postgres) : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);
    private readonly ConfiguredKeyEncryptionKey _master = new("k1", RandomNumberGenerator.GetBytes(32));
    private readonly string _schema = postgres.Schema();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _master.Dispose();

    private NpgsqlBlobStore Store(bool ensureSchema = true) => new(postgres.DataSource, _schema, ensureSchema);

    private static BlobInfo Info(Guid tenant, Guid? id = null) => new(tenant, id ?? Guid.CreateVersion7(), FileTypes.Jpeg, 10, new string('a', 64), "tdp1.sealed", Now);

    private static byte[] Random(int length) => RandomNumberGenerator.GetBytes(length);

    private static async Task<byte[]> ReadAll(Stream stream, int bufferSize = 81920)
    {
        await using (stream)
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, bufferSize, Ct);
            return copy.ToArray();
        }
    }

    private async Task<long> Count(string table, Guid tenant)
        => (long)(await postgres.Scalar($"SELECT count(*) FROM {_schema}.{table} WHERE tenant = '{tenant}'"))!;

    [Fact]
    public async Task A_photo_Should_round_trip_through_the_file_store_over_PostgreSQL()
    {
        var time = new FakeTimeProvider(Now);
        var keys = new InMemoryKeyStore(_master, time);
        var files = new FileStore(Store(), keys, time);
        var context = OperationContext.Start(Actor.User("ada"), Id<ITenant>.New(), time);
        var photo = Random(700_000);
        new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.CopyTo(photo, 0);

        var stored = (await files.Put(context, new MemoryStream(photo), "image/jpeg", new FileRules { Types = [FileTypes.Jpeg] }, Ct)).GetValueOrThrow();
        (await files.Open(context, stored, Ct)).TryGetValue(out Stream? content).ShouldBeTrue();

        (await ReadAll(content!)).ShouldBe(photo);
        stored.ContentType.ShouldBe(FileTypes.Jpeg);
        (await Count("file_chunks", context.Tenant.GetValueOrThrow().Value)).ShouldBe(3);   // 700 000 bytes and tags in 256 KiB rows
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(NpgsqlBlobStore.ChunkSize - 1, 1)]
    [InlineData(NpgsqlBlobStore.ChunkSize, 1)]
    [InlineData(NpgsqlBlobStore.ChunkSize + 1, 2)]
    [InlineData(2 * NpgsqlBlobStore.ChunkSize, 2)]
    public async Task Put_and_Open_Should_keep_every_byte_at_the_chunk_boundaries(int length, int chunks)
    {
        var store = Store();
        var tenant = Guid.CreateVersion7();
        var info = Info(tenant);
        var bytes = Random(length);

        await store.Put(info, new TrickleStream(bytes), Ct);
        var blob = (await store.Open(tenant, info.Id, Ct)).ShouldNotBeNull();

        blob.Info.ShouldBe(info);
        blob.Ciphertext.Length.ShouldBe(length);
        (await ReadAll(blob.Ciphertext, bufferSize: 1000)).ShouldBe(bytes);
        (await Count("file_chunks", tenant)).ShouldBe(chunks);
    }

    [Fact]
    public async Task The_synchronous_Read_Should_return_the_same_bytes()
    {
        var store = Store();
        var info = Info(Guid.CreateVersion7());
        var bytes = Random(NpgsqlBlobStore.ChunkSize + 10);
        await store.Put(info, new MemoryStream(bytes), Ct);
        await using var stream = (await store.Open(info.Tenant, info.Id, Ct)).ShouldNotBeNull().Ciphertext;
        using var copy = new MemoryStream();
#pragma warning disable CA1849 // the synchronous path is the subject of this test
        stream.CopyTo(copy);
#pragma warning restore CA1849
        copy.ToArray().ShouldBe(bytes);
    }

    [Fact]
    public async Task A_second_blob_with_the_same_id_Should_throw_and_keep_the_first()
    {
        var store = Store();
        var info = Info(Guid.CreateVersion7());
        var first = Random(100);
        await store.Put(info, new MemoryStream(first), Ct);

        await Should.ThrowAsync<InvalidOperationException>(async () => await store.Put(info, new MemoryStream(Random(100)), Ct));

        (await ReadAll((await store.Open(info.Tenant, info.Id, Ct)).ShouldNotBeNull().Ciphertext)).ShouldBe(first);
    }

    [Fact]
    public async Task An_upload_that_fails_midway_Should_leave_nothing()
    {
        var store = Store();
        var info = Info(Guid.CreateVersion7());

        await Should.ThrowAsync<IOException>(async () => await store.Put(info, new FailingStream(Random(3 * NpgsqlBlobStore.ChunkSize)), Ct));

        (await store.Open(info.Tenant, info.Id, Ct)).ShouldBeNull();
        (await Count("files", info.Tenant)).ShouldBe(0);
        (await Count("file_chunks", info.Tenant)).ShouldBe(0);
    }

    [Fact]
    public async Task Another_tenant_Should_neither_open_nor_delete_the_blob()
    {
        var store = Store();
        var info = Info(Guid.CreateVersion7());
        await store.Put(info, new MemoryStream(Random(10)), Ct);
        var other = Guid.CreateVersion7();

        (await store.Open(other, info.Id, Ct)).ShouldBeNull();
        (await store.Delete(other, info.Id, Ct)).ShouldBeFalse();
        (await store.Open(info.Tenant, info.Id, Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Delete_Should_remove_the_header_and_the_chunks()
    {
        var store = Store();
        var info = Info(Guid.CreateVersion7());
        await store.Put(info, new MemoryStream(Random(NpgsqlBlobStore.ChunkSize * 2)), Ct);

        (await store.Delete(info.Tenant, info.Id, Ct)).ShouldBeTrue();

        (await store.Open(info.Tenant, info.Id, Ct)).ShouldBeNull();
        (await store.Delete(info.Tenant, info.Id, Ct)).ShouldBeFalse();
        (await Count("file_chunks", info.Tenant)).ShouldBe(0);
    }

    [Fact]
    public async Task A_blob_deleted_while_it_is_read_Should_throw_IOException()
    {
        var store = Store();
        var info = Info(Guid.CreateVersion7());
        await store.Put(info, new MemoryStream(Random(NpgsqlBlobStore.ChunkSize * 2)), Ct);
        await using var stream = (await store.Open(info.Tenant, info.Id, Ct)).ShouldNotBeNull().Ciphertext;
        var buffer = new byte[NpgsqlBlobStore.ChunkSize];
        (await stream.ReadAtLeastAsync(buffer, buffer.Length, cancellationToken: Ct)).ShouldBe(buffer.Length);

        await store.Delete(info.Tenant, info.Id, Ct);

        (await Should.ThrowAsync<IOException>(async () => await stream.ReadAtLeastAsync(buffer, 1, cancellationToken: Ct))).Message.ShouldContain("deleted while it was read");
    }

    [Fact]
    public async Task ForgetTenant_Should_delete_only_that_tenants_blobs()
    {
        var store = Store();
        var gone = Guid.CreateVersion7();
        var kept = Guid.CreateVersion7();
        await store.Put(Info(gone), new MemoryStream(Random(10)), Ct);
        await store.Put(Info(gone), new MemoryStream(Random(10)), Ct);
        var keep = Info(kept);
        await store.Put(keep, new MemoryStream(Random(10)), Ct);

        (await store.ForgetTenant(gone, Ct)).ShouldBe(2);

        (await Count("files", gone)).ShouldBe(0);
        (await Count("file_chunks", gone)).ShouldBe(0);
        (await store.Open(kept, keep.Id, Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task A_changed_chunk_in_the_database_Should_fail_the_decryption()
    {
        var time = new FakeTimeProvider(Now);
        var files = new FileStore(Store(), new InMemoryKeyStore(_master, time), time);
        var context = OperationContext.Start(Actor.User("ada"), Id<ITenant>.New(), time);
        var photo = Random(1000);
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(photo, 0);
        var stored = (await files.Put(context, new MemoryStream(photo), null, new FileRules { Types = [FileTypes.Png] }, Ct)).GetValueOrThrow();

        // one bit, whatever it was: one encrypted byte in 256 is already the value that a fixed one would put there
        await postgres.Execute($"UPDATE {_schema}.file_chunks SET bytes = set_byte(bytes, 99, get_byte(bytes, 99) # 1) WHERE id = '{stored.Id.Value}'");

        (await files.Open(context, stored, Ct)).TryGetValue(out Stream? content).ShouldBeTrue();
        await Should.ThrowAsync<CryptographicException>(async () => await ReadAll(content!));
    }

    [Fact]
    public async Task Script_Should_be_idempotent_and_create_both_tables()
    {
        var store = Store(ensureSchema: false);
        await postgres.Execute(store.Script());
        await postgres.Execute(store.Script());

        (await postgres.Scalar($"SELECT count(*) FROM information_schema.tables WHERE table_schema = '{_schema}' AND table_name IN ('files', 'file_chunks')")).ShouldBe(2L);
    }

    [Fact]
    public async Task Without_ensureSchema_the_store_Should_not_create_tables()
    {
        var store = Store(ensureSchema: false);

        await Should.ThrowAsync<PostgresException>(async () => await store.Open(Guid.CreateVersion7(), Guid.CreateVersion7(), Ct));

        await store.Prepare(Ct);
        (await store.Open(Guid.CreateVersion7(), Guid.CreateVersion7(), Ct)).ShouldBeNull();
    }

    [Theory]
    [InlineData("Tarol")]
    [InlineData("tarol; DROP TABLE x")]
    [InlineData("")]
    public void A_schema_that_is_not_a_lowercase_identifier_Should_throw(string schema)
        => Should.Throw<ArgumentException>(() => new NpgsqlBlobStore(postgres.DataSource, schema));
}

/// <summary>A stream that returns at most 1000 bytes per read, so <see cref="NpgsqlBlobStore.Put"/> must fill its chunks itself.</summary>
internal sealed class TrickleStream(byte[] bytes) : MemoryStream(bytes, writable: false)
{
    public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1000));

    public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 1000)]);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => base.ReadAsync(buffer[..Math.Min(buffer.Length, 1000)], cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => base.ReadAsync(buffer, offset, Math.Min(count, 1000), cancellationToken);
}

/// <summary>A stream that throws after two chunks.</summary>
internal sealed class FailingStream(byte[] bytes) : MemoryStream(bytes, writable: false)
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => Position >= 2 * NpgsqlBlobStore.ChunkSize ? throw new IOException("the client went away") : base.ReadAsync(buffer, cancellationToken);
}
