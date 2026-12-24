using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Tarol.Kernel;
using Tarol.Persistence.Contract;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Npgsql.IntegrationTests;

/// <summary>GAP-1: a missing connection string outside Development stops the start instead of running in memory.</summary>
[Trait("Category", "Integration")]
public sealed class NpgsqlOrInMemoryStoreTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (ServiceCollection Services, TarolBuilder Builder) Tarol()
    {
        var services = new ServiceCollection();
        return (services, new TarolBuilder(services, new JsonSerializerOptions(ContractJson.Default.Options), Postgres.Codec()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Without_a_connection_string_outside_Development_the_start_is_refused(string? connectionString)
    {
        var (services, builder) = Tarol();

        var refused = Should.Throw<InvalidOperationException>(()
            => builder.UseNpgsqlOrInMemoryStore(connectionString, new Environment("Production"), setting: "ConnectionStrings:Shop"));

        refused.Message.ShouldContain("ConnectionStrings:Shop");
        refused.Message.ShouldContain("'Production'");
        refused.Message.ShouldContain("allowInMemory: true");
        builder.HasStore.ShouldBeFalse();
        services.ShouldNotContain(d => d.ServiceType == typeof(IAggregateStore));
    }

    [Theory]
    [InlineData("Development", false)]
    [InlineData("Production", true)]
    public async Task In_Development_or_when_allowed_the_store_is_in_memory_with_the_options_lookups(string environment, bool allow)
    {
        var (services, builder) = Tarol();
        var options = new NpgsqlStoreOptions { Lookups = new StoreLookups().Define<Component>("name", c => c.Name) };

        builder.UseNpgsqlOrInMemoryStore(null, new Environment(environment), options, allowInMemory: allow);

        builder.UsesInMemoryStore.ShouldBeTrue();
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IAggregateStore>().ShouldBeOfType<InMemoryAggregateStore>();
        var context = OperationContext.Start(Actor.User("alice"), Id<ITenant>.New(TimeProvider.System), TimeProvider.System);
        (await provider.GetRequiredService<IAggregateStore>().Find<Component>("name", "Billing", context, Ct)).IsNone.ShouldBeTrue();   // the lookup is defined
    }

    [Fact]
    public async Task With_a_connection_string_the_store_is_PostgreSQL_in_every_environment()
    {
        var (services, builder) = Tarol();

        builder.UseNpgsqlOrInMemoryStore(postgres.ConnectionString, new Environment("Production"), new NpgsqlStoreOptions { Schema = postgres.NewSchema() });

        builder.UsesInMemoryStore.ShouldBeFalse();
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IAggregateStore>().ShouldBeOfType<NpgsqlAggregateStore>();
        TarolStore.InMemoryOutsideDevelopment(provider).ShouldBeNull();
        (await TarolStore.IsEmpty(provider, Ct)).ShouldBeTrue();                                    // it reaches the database
        await provider.GetRequiredService<NpgsqlDataSource>().DisposeAsync();
    }

    private sealed class Environment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "tests";

        public string ContentRootPath { get; set; } = "";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
