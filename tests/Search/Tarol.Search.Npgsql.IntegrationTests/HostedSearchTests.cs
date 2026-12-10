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
