using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tarol.Changes;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Persistence.Npgsql;
using Tarol.Search.Contract;
using Tarol.StronglyTypedId;

namespace Tarol.Search.Npgsql.IntegrationTests;

/// <summary>The search host in a real host on a fresh schema (N-36): it reads the feed only after the store's schema is ensured.</summary>
[Trait("Category", "Integration")]
public sealed class HostedSearchTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Search_added_before_the_store_starts_after_the_schema_without_a_warning()
    {
        var schema = postgres.Schema();
        var logs = new Captured();
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders().AddProvider(logs).SetMinimumLevel(LogLevel.Information);
        builder.Services.AddTarol(ContractJson.Default, static codec => codec.Add<Artwork>().Add<Artist>().Add<Note>())
            .AddSearch(static s => s.Add<Artwork>())                                    // before the store, as a generated host has it
            .UseNpgsqlStore(postgres.ConnectionString, new NpgsqlStoreOptions { Schema = schema })
            .UseNpgsqlSearch();
        using var host = builder.Build();

        host.Services.GetServices<IHostedService>().First().ShouldNotBeOfType<SearchHost>();
        await host.StartAsync(Ct);
        var context = OperationContext.Start(Actor.User("u"), Id<ITenant>.New(), TimeProvider.System);
        var position = (await host.Services.GetRequiredService<IAggregateStore>().Append(Artwork.Create("Harbour at dawn", "boats"), 0, context, Option.None, Ct))
            .GetValueOrThrow();
        (await host.Services.GetRequiredService<SearchHost>().WaitFor(position, TimeSpan.FromSeconds(20), Ct)).ShouldBeTrue();
        var found = (await host.Services.GetRequiredService<ISearch>().Search(new SearchQuery("harbour"), context, Ct)).GetValueOrThrow();
        await host.StopAsync(Ct);

        found.Items.ShouldHaveSingleItem();
        logs.Entries.Where(static e => e.Level >= LogLevel.Warning).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_document_above_the_limit_of_a_tsvector_is_found_and_does_not_stop_the_search_of_another_tenant()
    {
        var schema = postgres.Schema();
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddTarol(ContractJson.Default, static codec => codec.Add<Artwork>().Add<Artist>().Add<Note>())
            .UseNpgsqlStore(postgres.ConnectionString, new NpgsqlStoreOptions { Schema = schema })
            .AddSearch(static s => s.Add<Artwork>())
            .UseNpgsqlSearch();
        using var host = builder.Build();
        await host.StartAsync(Ct);
        var (a, b) = (OperationContext.Start(Actor.User("a"), Id<ITenant>.New(), TimeProvider.System), OperationContext.Start(Actor.User("b"), Id<ITenant>.New(), TimeProvider.System));
        var store = host.Services.GetRequiredService<IAggregateStore>();
        var words = string.Join(' ', Enumerable.Range(0, 200_000).Select(static i => $"w{i:x8}"));      // above a tsvector's 1 MB
        _ = await store.Append(Artwork.Create("Before", "boats"), 0, b, Option.None, Ct);
        _ = await store.Append(Artwork.Create("Lighthouse", words), 0, a, Option.None, Ct);
        var after = (await store.Append(Artwork.Create("Harbour at dawn", "boats"), 0, b, Option.None, Ct)).GetValueOrThrow();

        var passed = await host.Services.GetRequiredService<SearchHost>().WaitFor(after, TimeSpan.FromSeconds(20), Ct);
        var found = (await host.Services.GetRequiredService<ISearch>().Search(new SearchQuery("harbour"), b, Ct)).GetValueOrThrow();
        var large = (await host.Services.GetRequiredService<ISearch>().Search(new SearchQuery("lighthouse"), a, Ct)).GetValueOrThrow();
        await host.StopAsync(Ct);

        passed.ShouldBeTrue("the search index stopped at another tenant's document");
        found.Items.ShouldHaveSingleItem();
        large.Items.ShouldHaveSingleItem();
    }

    private sealed class Captured : ILoggerProvider, ILogger
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_entries)
                    return [.. _entries];
            }
        }

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_entries)
                _entries.Add((logLevel, formatter(state, exception) + (exception is null ? "" : " " + exception.Message)));
        }

        public void Dispose()
        {
        }
    }
}
