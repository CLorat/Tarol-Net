using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Tarol.DataProtection.Tests;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using Tarol.Primitives;
using Tarol.Queries;
using Tarol.Queries.Npgsql;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.DataProtection.IntegrationTests;

[Projection("customers", Version = 2)]
public sealed partial record CustomerRow2(Guid Id, string? Name, string? Email, [Sort] string Country, int Renames)
{
    public static CustomerRow2 When(Customer.Registered e, RecordedEvent r) => new(r.StreamId, e.Name, e.Email, e.Country, 0);

    public CustomerRow2 When(Customer.Renamed e) => this with { Name = e.Name, Renames = Renames + 1 };
}

/// <summary>Version 1 keeps a copy of the customer's name, version 2 no longer does.</summary>
[Projection("labels", Version = 1)]
public sealed partial record LabelRow(Guid Id, Guid Customer, decimal Total)
{
    [From<CustomerRow>(nameof(Customer), nameof(CustomerRow.Name))]
    public string? Recipient { get; init; }

    public static LabelRow When(Order.Placed e, RecordedEvent r) => new(r.StreamId, e.Customer, e.Total);
}

[Projection("labels", Version = 2)]
public sealed partial record LabelRow2(Guid Id, Guid Customer, decimal Total)
{
    public static LabelRow2 When(Order.Placed e, RecordedEvent r) => new(r.StreamId, e.Customer, e.Total);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Customer.Registered))]
[JsonSerializable(typeof(Customer.Renamed))]
[JsonSerializable(typeof(Order.Placed))]
[JsonSerializable(typeof(CustomerRow))]
[JsonSerializable(typeof(CustomerRow2))]
[JsonSerializable(typeof(LabelRow))]
[JsonSerializable(typeof(LabelRow2))]
public partial class VersionJson : JsonSerializerContext;

/// <summary>An erasure and a retention reach every stored version of a projection, not only the one the erasing process runs.</summary>
[Trait("Category", "Integration")]
public sealed class StoredVersionTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly OperationContext _context = OperationContext.Start(Actor.User("alice"), Id<ITenant>.New(), TimeProvider.System);

    private Guid Tenant => _context.Tenant.GetValueOrThrow().Value;

    private async Task<ServiceProvider> Process(string schema, string connection, Action<ProjectionsBuilder> projections)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tarol:DataProtection:MasterKey"] = App.MasterKey,
            ["Tarol:Retention:customer:Days"] = "1",
        }).Build());
        services.AddLogging();
        var json = new JsonSerializerOptions(VersionJson.Default.Options);
        _ = new TarolBuilder(services, json, new EventCodec(json).Add<Customer>().Add<Order>())
            .UseNpgsqlStore(connection, new NpgsqlStoreOptions { Schema = schema })
            .UseNpgsqlKeyStore(new NpgsqlKeyStoreOptions { Schema = schema })
            .UseNpgsqlReadModels(new NpgsqlReadModelOptions { Schema = schema })
            .AddProjections(projections)
            .AddDataProtection();
        var provider = services.BuildServiceProvider();
        foreach (var hosted in provider.GetServices<IHostedService>().Where(static h => h.GetType().Name is "EnsureSchemaService"))
            await hosted.StartAsync(Ct);
        await Project(provider);
        return provider;
    }

    private async Task Project(IServiceProvider services)
    {
        await postgres.FeedShowsCommits(Ct);
        foreach (var host in services.GetServices<ProjectionHost>())
            await host.CatchUp(Ct);
    }

    private async Task Commit<T>(IServiceProvider services, T aggregate, long expected = 0)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        (await services.GetRequiredService<IAggregateStore>().Append(aggregate, expected, _context, Option.None, Ct)).ToResult().ShouldBe(Result.Success());
        AggregateChanges.Committed(aggregate);
    }

    private async Task<string> Rows(string table)
    {
        await using var db = NpgsqlDataSource.Create(postgres.ConnectionString);
        await using var command = db.CreateCommand($"SELECT coalesce(string_agg(doc::text, E'\n' ORDER BY id), '') FROM {table}");
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    private Task<ServiceProvider> Old(string schema) => Process(schema, postgres.ConnectionString, static p => p.Add<CustomerRow>().Add<LabelRow>());

    private Task<ServiceProvider> New(string schema) => Process(schema, postgres.ConnectionString, static p => p.Add<CustomerRow2>().Add<LabelRow2>());

    [Fact]
    public async Task An_erasure_reaches_the_rows_of_a_superseded_version_and_their_copies()
    {
        var schema = postgres.NewSchema();
        await using var old = await Old(schema);
        var ada = Customer.Register(Id<Customer>.New(), "Ada", "ada@example.org", "GB");
        var bob = Customer.Register(Id<Customer>.New(), "Bob", "bob@example.org", "FR");
        await Commit(old, ada);
        await Commit(old, bob);
        await Commit(old, Order.Place(Id<Order>.New(), ada.Id.Value, "x", 1m));
        await Commit(old, Order.Place(Id<Order>.New(), bob.Id.Value, "y", 2m));
        await Project(old);
        (await Rows(schema + ".rm_labels_v1")).ShouldContain("Ada");
        await using var current = await New(schema);

        await current.GetRequiredService<IDataSubjects>().EraseSubject(Tenant, ada.Id.Value, "operator", Ct);

        foreach (var table in new[] { "rm_customers_v1", "rm_labels_v1", "rm_customers_v2" })
        {
            var rows = await Rows($"{schema}.{table}");
            rows.ShouldNotContain("Ada", Case.Sensitive, table);
            rows.ShouldNotContain("ada@", Case.Sensitive, table);
            rows.ShouldContain("Bob", Case.Sensitive, table);
        }
        (await Rows(schema + ".rm_labels_v2")).Split('\n').Length.ShouldBe(2);
        (await Rows(schema + ".rm_customers_v2")).ShouldContain("GB");
    }

    [Fact]
    public async Task A_process_that_still_runs_the_other_version_builds_the_rows_again_without_the_erased_data()
    {
        var schema = postgres.NewSchema();
        await using var old = await Old(schema);
        var ada = Customer.Register(Id<Customer>.New(), "Ada", "ada@example.org", "GB");
        await Commit(old, ada);
        await Commit(old, Order.Place(Id<Order>.New(), ada.Id.Value, "x", 1m));
        await Project(old);
        await using var current = await New(schema);

        await old.GetRequiredService<IDataSubjects>().EraseSubject(Tenant, ada.Id.Value, "operator", Ct);     // from the old one: v2 is newer
        (await Rows(schema + ".rm_customers_v2")).ShouldNotContain("Ada");
        await using (var restarted = await New(schema))
        {
            (await Rows(schema + ".rm_customers_v2")).ShouldContain("GB");
            (await Rows(schema + ".rm_labels_v2")).ShouldContain(ada.Id.Value.ToString());
            (await restarted.GetRequiredService<IProjectionQuarantine>().Load("customers", 2, Ct)).ShouldBeEmpty();
        }

        await using var again = await Old(schema);
        (await Rows(schema + ".rm_customers_v1")).ShouldContain("GB");
    }

    [Fact]
    public async Task A_tenants_erasure_empties_the_other_versions_of_the_tenants_rows()
    {
        var schema = postgres.NewSchema();
        await using var old = await Old(schema);
        await Commit(old, Customer.Register(Id<Customer>.New(), "Ada", "ada@example.org", "GB"));
        await Project(old);
        await using var current = await New(schema);

        await current.GetRequiredService<IDataSubjects>().EraseTenant(Tenant, "operator", Ct);

        (await Rows(schema + ".rm_customers_v1")).ShouldBe("");
        (await Rows(schema + ".rm_customers_v2")).ShouldNotContain("Ada");
    }

    [Fact]
    public async Task Retention_reaches_the_rows_of_a_superseded_version()
    {
        var schema = postgres.NewSchema();
        await using var old = await Old(schema);
        var ada = Customer.Register(Id<Customer>.New(), "Ada", "ada@example.org", "GB");
        await Commit(old, ada);
        await Commit(old, Order.Place(Id<Order>.New(), ada.Id.Value, "x", 1m));
        await Project(old);
        await using var current = await New(schema);
        var retention = current.GetServices<MaintenanceTask>().Single(static t => t.Name == "tarol.retention");

        (await retention.Run(current, TimeProvider.System.GetUtcNow().AddDays(3), Ct)).ShouldBe(1);

        foreach (var table in new[] { "rm_customers_v1", "rm_labels_v1", "rm_customers_v2" })
            (await Rows($"{schema}.{table}")).ShouldNotContain("Ada", Case.Sensitive, table);
    }
}
