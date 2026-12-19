using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using Tarol.StronglyTypedId;

namespace Tarol.Files.Npgsql.IntegrationTests;

/// <summary>An event that keeps a photo.</summary>
public sealed record PhotoSet(FileRef Photo);

[JsonSerializable(typeof(PhotoSet))]
internal sealed partial class TestJson : JsonSerializerContext;

[Trait("Category", "Integration")]
public sealed class RegistrationTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ServiceCollection Services(out TarolBuilder builder)
    {
        var services = new ServiceCollection();
        services.AddSingleton(postgres.DataSource);
        services.AddSingleton<IKeyEncryptionKey>(new ConfiguredKeyEncryptionKey("k1", RandomNumberGenerator.GetBytes(32)));
        services.AddSingleton<IKeyStore>(static p => new InMemoryKeyStore(p.GetRequiredService<IKeyEncryptionKey>(), p.GetRequiredService<TimeProvider>()));
        var json = new JsonSerializerOptions(TestJson.Default.Options);
        builder = new TarolBuilder(services, json, new EventCodec(json));
        return services;
    }

    [Fact]
    public async Task UseNpgsqlBlobStore_Should_store_files_in_the_given_schema_after_TarolStore_Prepare()
    {
        var schema = postgres.Schema();
        var services = Services(out var builder);
        builder.AddFiles().UseNpgsqlBlobStore(schema);
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IBlobStore>().ShouldBeSameAs(provider.GetRequiredService<NpgsqlBlobStore>());
        await TarolStore.Prepare(provider, Ct);
        (await postgres.Scalar($"SELECT count(*) FROM information_schema.tables WHERE table_schema = '{schema}' AND table_name = 'files'")).ShouldBe(1L);

        var context = OperationContext.Start(Actor.User("ada"), Id<ITenant>.New(), TimeProvider.System);
        var pdf = "%PDF-1.7\n"u8.ToArray().Concat(RandomNumberGenerator.GetBytes(500)).ToArray();
        var files = provider.GetRequiredService<IFileStore>();
        var stored = (await files.Put(context, new MemoryStream(pdf), "application/pdf", new FileRules { Types = [FileTypes.Pdf] }, Ct)).GetValueOrThrow();
        (await files.Open(context, stored, Ct)).IsSome.ShouldBeTrue();
    }

    [Fact]
    public async Task The_skill_and_readme_registration_Should_resolve_the_file_store_over_PostgreSQL()
    {
        var services = Services(out var builder);
        builder.UseNpgsqlStore(postgres.ConnectionString)
            .UseNpgsqlKeyStore()
            .AddFiles()
            .UseNpgsqlBlobStore();
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IFileStore>().ShouldBeOfType<FileStore>();
        provider.GetRequiredService<NpgsqlBlobStore>().Schema.ShouldBe(NpgsqlSchema.DefaultSchema);
        provider.GetServices<StorePreparation>().Select(static p => p.Name).ShouldContain("files");
    }

    [Fact]
    public async Task The_schema_Should_default_to_the_event_stores()
    {
        var schema = postgres.Schema();
        var services = Services(out var builder);
        builder.UseNpgsqlStore(static p => p.GetRequiredService<NpgsqlDataSource>(), new NpgsqlStoreOptions { Schema = schema }, ensureSchema: false)
            .AddFiles().UseNpgsqlBlobStore();
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<NpgsqlBlobStore>().Schema.ShouldBe(schema);
    }

    [Fact]
    public async Task Without_an_event_store_the_schema_Should_be_tarol()
    {
        var services = Services(out var builder);
        builder.UseNpgsqlBlobStore();
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<NpgsqlBlobStore>().Schema.ShouldBe(NpgsqlSchema.DefaultSchema);
    }

    [Fact]
    public void A_second_provider_Should_throw_either_way()
    {
        Services(out var first).AddSingleton<IBlobStore>(new InMemoryBlobStore());
        Should.Throw<InvalidOperationException>(() => first.UseNpgsqlBlobStore()).Message.ShouldContain("one provider");

        Services(out var second);
        second.UseNpgsqlBlobStore();
        Should.Throw<InvalidOperationException>(() => second.UseInMemoryBlobStore()).Message.ShouldContain("one provider");
    }

    [Fact]
    public async Task The_files_participant_Should_delete_an_erased_tenants_files()
    {
        var schema = postgres.Schema();
        var services = Services(out var builder);
        builder.AddFiles().UseNpgsqlBlobStore(schema);
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<NpgsqlBlobStore>();
        var tenant = Guid.CreateVersion7();
        var info = new BlobInfo(tenant, Guid.CreateVersion7(), FileTypes.Png, 3, new string('b', 64), "tdp1.x", new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero));
        await store.Put(info, new MemoryStream([1, 2, 3]), Ct);

        var participant = provider.GetServices<ErasureParticipant>().Single(p => p.Name == "files");
        await participant.ForgetTenant(tenant, Ct);

        (await store.Open(tenant, info.Id, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task With_ensureSchema_false_no_preparation_Should_be_registered()
    {
        var services = Services(out var builder);
        builder.UseNpgsqlBlobStore(postgres.Schema(), ensureSchema: false);
        await using var provider = services.BuildServiceProvider();

        provider.GetServices<StorePreparation>().ShouldNotContain(p => p.Name == "files");
    }
}
