using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.Results;
using Tarol.StronglyTypedId;
using Tarol.Validations;

namespace Tarol.Changes.Tests;

/// <summary>A change with a list input: a seed leaves an absent list empty.</summary>
public sealed partial record TagAuction(Id<Auction> Auction, string[] Tags) : IChange<Auction>
{
    public Result Execute(Auction auction, ChangeContext context) => Tags.Length == 0 ? auction.Touch() : Error.Conflict("Auction.Tagged");
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(Auction.Opened))]
[JsonSerializable(typeof(Auction.Closed))]
[JsonSerializable(typeof(Auction.Settled))]
[JsonSerializable(typeof(Auction.Sabotaged))]
[JsonSerializable(typeof(Bid.Placed))]
[JsonSerializable(typeof(Bid.Won))]
[JsonSerializable(typeof(Bid.Lost))]
[JsonSerializable(typeof(CreateAuction))]
[JsonSerializable(typeof(PlaceBid))]
[JsonSerializable(typeof(CloseAuction))]
[JsonSerializable(typeof(TagAuction))]
public sealed partial class SeedJson : JsonSerializerContext;

/// <summary>N-40: the seed runner Tarol-Language's generated seeds call, with the same steps, names and refusals.</summary>
public sealed class SeedTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Json = ValueObjectJson.Options(SeedJson.Default);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonTypeInfo<T> Info<T>() => Json.GetTypeInfo<T>();

    private static readonly SeedRunner Runner = new("Auctions", [
        new SeedCommand<CreateAuction>("CreateAuction", "Auction", Info<CreateAuction>(), static (p, c, x, t) => p.Run(c, x, cancellationToken: t))
            { Members = ["lot", "title", "reserve", "endsAt"], Required = ["lot", "title", "reserve", "endsAt"], Title = "lot" },
        new SeedCommand<PlaceBid>("PlaceBid", "Auction", Info<PlaceBid>(), static (p, c, x, t) => p.Run(c, x, cancellationToken: t))
            { Members = ["auction", "amount"], Required = ["auction", "amount"], References = [new("auction", "Auction")] },
        new SeedCommand<CloseAuction>("CloseAuction", "Auction", Info<CloseAuction>(), static (p, c, x, t) => p.Run(c, x, cancellationToken: t))
            { Members = ["auction"], Required = ["auction"], References = [new("auction", "Auction")] },
        new SeedCommand<TagAuction>("TagAuction", "Auction", Info<TagAuction>(), static (p, c, x, t) => p.Run(c, x, cancellationToken: t))
            { Members = ["auction", "tags"], Required = ["auction"], Lists = ["tags"], References = [new("auction", "Auction")] },
    ]);

    private static string Create(string lot, string? name = null)
        => $$"""{ "CreateAuction": { "lot": "{{lot}}", "title": "Sunflowers", "reserve": 100, "endsAt": "2026-12-22T12:00:00Z" }{{(name is null ? "" : $", \"as\": \"{name}\"")}} }""";

    private static MemoryStream File(params string[] steps) => new MemoryStream(Encoding.UTF8.GetBytes($$"""{ "steps": [{{string.Join(", ", steps)}}] }"""));

    private static async Task<(ChangeTest Test, int Steps)> Run(params string[] steps)
    {
        var test = ChangeTest.At(Start, TestJson.Default.Options);
        var count = await Runner.Run(test.Pipeline, test.Context(Actor.System("Seed")), File(steps), Ct);
        return (test, count);
    }

    private static async Task<string> Refused(params string[] steps)
        => (await Should.ThrowAsync<InvalidOperationException>(() => Run(steps))).Message;

    private static async Task<List<string>> Lots(ChangeTest test)
    {
        var lots = new List<string>();
        await foreach (var e in test.Store.ReadAll(GlobalPosition.Start, 100, Ct))
            if (e.Event.Event.Event is Auction.Opened opened)
                lots.Add(opened.Lot);
        return lots;
    }

    [Fact]
    public async Task Runs_the_steps_in_order_naming_items_by_their_title_or_as()
    {
        var (test, steps) = await Run(
            Create("L-1"),
            Create("L-2", "second"),
            """{ "PlaceBid": { "auction": "L-1", "amount": 120 }, "$comment": "by its title" }""",
            """{ "CloseAuction": { "auction": "second" } }""",
            """{ "TagAuction": { "auction": "L-1" } }""");

        steps.ShouldBe(5);
        (await Lots(test)).ShouldBe(["L-1", "L-2"]);
        var events = new List<object>();
        await foreach (var e in test.Store.ReadAll(GlobalPosition.Start, 100, Ct))
            events.Add(e.Event.Event.Event);
        events.OfType<Bid.Placed>().ShouldHaveSingleItem().Amount.ShouldBe(120);
        events.OfType<Auction.Closed>().ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("""{ "OpenGallery": { } }""", "seed step 1 (OpenGallery): OpenGallery is no command of Auctions")]
    [InlineData("""{ "CreateAuction": { "lot": "L-1", "title": "Sunflowers", "reserve": 100, "endsAt": "2026-12-22T12:00:00Z", "colour": "red" } }""", "seed step 1 (CreateAuction L-1): no input colour")]
    [InlineData("""{ "CreateAuction": { "lot": "L-1", "title": "Sunflowers", "endsAt": "2026-12-22T12:00:00Z" } }""", "seed step 1 (CreateAuction L-1): reserve is missing")]
    [InlineData("""{ "PlaceBid": { "auction": "L-9", "amount": 120 } }""", "seed step 1 (PlaceBid): unknown Auction L-9")]
    [InlineData("""{ "PlaceBid": { "auction": 7, "amount": 120 } }""", "seed step 1 (PlaceBid): a Auction is named by a text")]
    [InlineData("""{ "PlaceBid": { "auction": "L-1" }, "CloseAuction": { "auction": "L-1" } }""", "seed step 1: a step names one command, not 2")]
    [InlineData("""[]""", "seed step 1: a step is an object")]
    [InlineData("""{ "CloseAuction": [] }""", "seed step 1 (CloseAuction): the command's input is an object")]
    public async Task Refuses_a_malformed_step_naming_it(string step, string message)
        => (await Refused(step)).ShouldBe(message);

    [Fact]
    public async Task Refuses_a_name_two_items_share_and_a_name_given_twice()
    {
        (await Refused(Create("L-1"), Create("L-1"), """{ "CloseAuction": { "auction": "L-1" } }"""))
            .ShouldBe("seed step 3 (CloseAuction): two items are named Auction L-1; name one with \"as\"");
        (await Refused(Create("L-1", "first"), Create("L-2", "first")))
            .ShouldBe("seed step 2 (CreateAuction first): an earlier step named a Auction first");
        // a name given with "as" wins over another item's title
        var (test, _) = await Run(Create("L-1"), Create("L-2", "L-1"), """{ "CloseAuction": { "auction": "L-1" } }""");
        (await Lots(test)).ShouldBe(["L-1", "L-2"]);
    }

    [Fact]
    public async Task Stops_at_the_first_refusal_naming_the_step_and_the_pipelines_answer()
    {
        var message = await Refused(Create("L-1"), """{ "TagAuction": { "auction": "L-1", "tags": ["rare"] } }""", Create("L-2"));

        message.ShouldStartWith("seed step 2 (TagAuction): ");
        message.ShouldContain("Auction.Tagged");
    }

    [Fact]
    public async Task Refuses_an_input_the_API_would_not_read_and_a_file_without_steps()
    {
        (await Refused("""{ "PlaceBid": { "auction": "L-1", "amount": "much" } }""".Replace("\"L-1\"", "\"x\"", StringComparison.Ordinal), Create("x")))
            .ShouldStartWith("seed step 1 (PlaceBid): unknown Auction x");
        (await Refused(Create("L-1"), """{ "PlaceBid": { "auction": "L-1", "amount": "much" } }"""))
            .ShouldStartWith("seed step 2 (PlaceBid): The JSON value could not be converted");
        var test = ChangeTest.At(Start, TestJson.Default.Options);
        (await Should.ThrowAsync<InvalidOperationException>(() => Runner.Run(test.Pipeline, test.Context(), new MemoryStream("{}"u8.ToArray()), Ct)))
            .Message.ShouldBe("seed: the file has no steps");
    }

    [Fact]
    public async Task RunIfEmpty_fills_an_empty_store_once_as_the_seed_actor()
    {
        var path = Path.Combine(Path.GetTempPath(), $"seed-{Guid.NewGuid():N}.json");
        await System.IO.File.WriteAllTextAsync(path, $$"""{ "steps": [{{Create("L-1")}}] }""", Ct);
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(new FakeTimeProvider(Start));   // the seed's endsAt is a fixed date
            services.AddTarol(SeedJson.Default, static codec => codec.Add<Auction>()).UseInMemoryStore();
            await using var provider = services.BuildServiceProvider();
            var tenant = Id<ITenant>.New();

            (await Runner.RunIfEmpty(provider, path, tenant, Ct)).ShouldBeTrue();
            (await Runner.RunIfEmpty(provider, path, tenant, Ct)).ShouldBeFalse();

            var recorded = new List<Tarol.Primitives.RecordedEvent>();
            await foreach (var e in provider.GetRequiredService<IEventFeed>().ReadAll(GlobalPosition.Start, 100, Ct))
                recorded.Add(e.Event);
            var opened = recorded.ShouldHaveSingleItem();
            opened.Context.Actor.ShouldBe(Actor.System("Seed"));
            opened.Context.Tenant.ShouldBe(tenant);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task RunIfEmpty_refuses_a_store_that_an_earlier_seed_filled_only_in_part()
    {
        // DATA-4: step 2 is refused after step 1 committed. The next start must not skip the seed as "the store holds data".
        var path = Path.Combine(Path.GetTempPath(), $"seed-{Guid.NewGuid():N}.json");
        await System.IO.File.WriteAllTextAsync(path,
            $$"""{ "steps": [{{Create("L-1")}}, { "TagAuction": { "auction": "L-1", "tags": ["rare"] } }, {{Create("L-2")}}] }""", Ct);
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(new FakeTimeProvider(Start));
            services.AddTarol(SeedJson.Default, static codec => codec.Add<Auction>()).UseInMemoryStore();
            await using var provider = services.BuildServiceProvider();
            var tenant = Id<ITenant>.New();

            var stopped = await Should.ThrowAsync<InvalidOperationException>(() => Runner.RunIfEmpty(provider, path, tenant, Ct));
            stopped.Message.ShouldStartWith("seed step 2 (TagAuction): ");
            (await TarolStore.IsEmpty(provider, Ct)).ShouldBeFalse();   // step 1 stays committed

            var refused = await Should.ThrowAsync<SeedIncompleteException>(() => Runner.RunIfEmpty(provider, path, tenant, Ct));
            refused.Seed.ShouldBe("Auctions");
            refused.Error.ShouldBe(stopped.Message);
            refused.Message.ShouldContain("the store holds a part of it");
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void Refuses_two_commands_of_one_name()
        => Should.Throw<ArgumentException>(() => new SeedRunner("Auctions", [Runner.Commands.First(), Runner.Commands.First()]))
            .Message.ShouldStartWith("Two seed commands are named CreateAuction.");
}
