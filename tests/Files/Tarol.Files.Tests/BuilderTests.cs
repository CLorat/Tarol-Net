using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Persistence;

namespace Tarol.Files.Tests;

public sealed class BuilderTests
{
    private static TarolBuilder Builder(IServiceCollection services)
    {
        var json = new JsonSerializerOptions(FilesJson.Default.Options);
        return new TarolBuilder(services, json, new EventCodec(json));
    }

    private static void KeyStore(IServiceCollection services)
    {
        services.AddSingleton<IKeyEncryptionKey>(new ConfiguredKeyEncryptionKey("k1", RandomNumberGenerator.GetBytes(32)));
        services.AddSingleton<IKeyStore>(static p => new InMemoryKeyStore(p.GetRequiredService<IKeyEncryptionKey>(), p.GetRequiredService<TimeProvider>()));
    }

    [Fact]
    public async Task AddFiles_Should_register_the_file_store_over_the_in_memory_blob_store()
    {
        var services = new ServiceCollection();
        KeyStore(services);
        Builder(services).AddFiles().UseInMemoryBlobStore();
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IFileStore>().ShouldBeOfType<FileStore>();
        provider.GetRequiredService<IBlobStore>().ShouldBeSameAs(provider.GetRequiredService<InMemoryBlobStore>());
    }

    [Fact]
    public async Task AddFiles_without_a_key_store_Should_throw_on_resolve()
    {
        var services = new ServiceCollection();
        Builder(services).AddFiles().UseInMemoryBlobStore();
        await using var provider = services.BuildServiceProvider();
        Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IFileStore>()).Message.ShouldContain("key store");
    }

    [Fact]
    public async Task AddFiles_without_a_blob_store_Should_throw_on_resolve()
    {
        var services = new ServiceCollection();
        KeyStore(services);
        Builder(services).AddFiles();
        await using var provider = services.BuildServiceProvider();
        Should.Throw<InvalidOperationException>(() => provider.GetRequiredService<IFileStore>()).Message.ShouldContain("blob store");
    }

    [Fact]
    public void A_second_blob_store_Should_be_refused()
    {
        var services = new ServiceCollection();
        var builder = Builder(services).UseInMemoryBlobStore();
        Should.Throw<InvalidOperationException>(() => builder.UseInMemoryBlobStore()).Message.ShouldContain("one provider");
    }
}
