using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tarol.Persistence.Contract;

namespace Tarol.Persistence.Tests;

/// <summary>GAP-1: an in-memory store outside Development does not go unnoticed.</summary>
public class InMemoryStoreNoticeTests
{
    private static (ServiceProvider Provider, Log Log, TarolBuilder Builder) Build(string? environment, bool inMemory = true)
    {
        var services = new ServiceCollection();
        var log = new Log();
        services.AddSingleton<ILoggerFactory>(log);
        if (environment is not null)
            services.AddSingleton<IHostEnvironment>(new Environment { EnvironmentName = environment });
        var json = new System.Text.Json.JsonSerializerOptions(ContractJson.Default.Options);
        var builder = new TarolBuilder(services, json, new EventCodec(json).Add<Component>());
        if (inMemory)
            builder.UseInMemoryStore();
        return (services.BuildServiceProvider(), log, builder);
    }

    /// <summary>What a worker or the first request does: the store is created, once.</summary>
    private static void Use(ServiceProvider provider)
    {
        provider.GetService<IAggregateStore>().ShouldBeSameAs(provider.GetService<IAggregateReader>());
        provider.GetServices<IHostedService>().ShouldBeEmpty();                                    // callers that expect only their own keep working
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task Outside_Development_the_in_memory_store_warns_once_when_it_is_created_and_says_so(string environment)
    {
        var (provider, log, builder) = Build(environment);
        await using var _ = provider;

        builder.UsesInMemoryStore.ShouldBeTrue();
        var problem = TarolStore.InMemoryOutsideDevelopment(provider).ShouldNotBeNull();
        problem.ShouldContain($"in memory in the environment '{environment}'");
        problem.ShouldContain("every event is lost when the process stops");
        log.Lines.ShouldBeEmpty();                                                                 // nothing before the store is created

        Use(provider);

        log.Lines.ShouldHaveSingleItem().ShouldBe((LogLevel.Warning, 8020, "Tarol.Persistence.InMemoryStore", "Tarol: " + problem));
    }

    [Fact]
    public async Task In_Development_and_without_an_environment_nothing_is_reported()
    {
        foreach (var environment in new[] { "Development", null })
        {
            var (provider, log, _) = Build(environment);
            await using var __ = provider;

            Use(provider);

            TarolStore.InMemoryOutsideDevelopment(provider).ShouldBeNull();
            log.Lines.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task Another_store_is_never_reported()
    {
        var (provider, log, builder) = Build("Production", inMemory: false);
        await using var _ = provider;

        Use(provider);

        builder.UsesInMemoryStore.ShouldBeFalse();
        TarolStore.InMemoryOutsideDevelopment(provider).ShouldBeNull();
        log.Lines.ShouldBeEmpty();
    }

    private sealed class Environment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";

        public string ApplicationName { get; set; } = "tests";

        public string ContentRootPath { get; set; } = "";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Log : ILoggerFactory
    {
        public List<(LogLevel Level, int Id, string Category, string Text)> Lines { get; } = [];

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(Log log, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => log.Lines.Add((logLevel, eventId.Id, category, formatter(state, exception)));
        }
    }
}
