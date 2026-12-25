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

public partial class Club : AggregateRoot<Club>
{
    public static Club Open(string title)
    {
        var club = new Club(Id<Club>.New());
        club.Raise(new Opened(title));
        return club;
    }

    public string Title { get; private set; } = "";

    public sealed record Opened(string Title) : Event;

    private void On(Opened e) => Title = e.Title;
}

public partial class Member : AggregateRoot<Member>
{
    public static Member Join(Guid club, string name, DateOnly birth)
    {
        var member = new Member(Id<Member>.New());
        member.Raise(new Joined(club, name, birth));
        return member;
    }

    public Guid Club { get; private set; }

    public sealed record Joined(Guid Club, [property: PersonalData] string? Name, [property: PersonalData] DateOnly? Birth) : Event;

    private void On(Joined e) => Club = e.Club;
}

public partial class Booking : AggregateRoot<Booking>
{
    public static Booking Book(Guid member, string room)
    {
        var booking = new Booking(Id<Booking>.New());
        booking.Raise(new Booked(member, room));
        return booking;
    }

    public Guid Guest { get; private set; }

    public sealed record Booked(Guid Member, string Room) : Event;

    private void On(Booked e) => Guest = e.Member;
}

public partial class Ticket : AggregateRoot<Ticket>
{
    public static Ticket Issue(Guid booking)
    {
        var ticket = new Ticket(Id<Ticket>.New());
        ticket.Raise(new Issued(booking));
        return ticket;
    }

    public Guid For { get; private set; }

    public sealed record Issued(Guid Booking) : Event;

    private void On(Issued e) => For = e.Booking;
}

[Projection("clubs", Version = 1)]
public sealed partial record ClubRow(Guid Id, string Title)
{
    [Count<MemberRow>(nameof(MemberRow.Club))] public int Members { get; init; }
    [Max<MemberRow>(nameof(MemberRow.Club), nameof(MemberRow.Birth))] public DateOnly? Youngest { get; init; }
    public static ClubRow When(Club.Opened e, RecordedEvent r) => new(r.StreamId, e.Title);
}

[Projection("clubs", Version = 2)]
public sealed partial record ClubRow2(Guid Id, string Title)
{
    [Count<MemberRow2>(nameof(MemberRow2.Club))] public int Members { get; init; }
    [Max<MemberRow2>(nameof(MemberRow2.Club), nameof(MemberRow2.Birth))] public DateOnly? Youngest { get; init; }
    public static ClubRow2 When(Club.Opened e, RecordedEvent r) => new(r.StreamId, e.Title);
}

[Projection("members", Version = 1)]
public sealed partial record MemberRow(Guid Id, Guid Club, string? Name, DateOnly? Birth)
{
    public static MemberRow When(Member.Joined e, RecordedEvent r) => new(r.StreamId, e.Club, e.Name, e.Birth);
}

[Projection("members", Version = 2)]
public sealed partial record MemberRow2(Guid Id, Guid Club, string? Name, DateOnly? Birth)
{
    public static MemberRow2 When(Member.Joined e, RecordedEvent r) => new(r.StreamId, e.Club, e.Name, e.Birth);
}

[Projection("bookings", Version = 1)]
public sealed partial record BookingRow(Guid Id, Guid Member, string Room)
{
    [From<MemberRow>(nameof(Member), nameof(MemberRow.Name))] public string? Guest { get; init; }
    public static BookingRow When(Booking.Booked e, RecordedEvent r) => new(r.StreamId, e.Member, e.Room);
}

[Projection("bookings", Version = 2)]
public sealed partial record BookingRow2(Guid Id, Guid Member, string Room)
{
    [From<MemberRow2>(nameof(Member), nameof(MemberRow2.Name))] public string? Guest { get; init; }
    public static BookingRow2 When(Booking.Booked e, RecordedEvent r) => new(r.StreamId, e.Member, e.Room);
}

[Projection("tickets", Version = 1)]
public sealed partial record TicketRow(Guid Id, Guid Booking)
{
    [From<BookingRow>(nameof(Booking), nameof(BookingRow.Guest))] public string? Holder { get; init; }
    [From<BookingRow>(nameof(Booking), nameof(BookingRow.Room))] public string Room { get; init; } = "";
    public static TicketRow When(Ticket.Issued e, RecordedEvent r) => new(r.StreamId, e.Booking);
}

[Projection("tickets", Version = 2)]
public sealed partial record TicketRow2(Guid Id, Guid Booking)
{
    [From<BookingRow2>(nameof(Booking), nameof(BookingRow2.Guest))] public string? Holder { get; init; }
    [From<BookingRow2>(nameof(Booking), nameof(BookingRow2.Room))] public string Room { get; init; } = "";
    public static TicketRow2 When(Ticket.Issued e, RecordedEvent r) => new(r.StreamId, e.Booking);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Club.Opened))]
[JsonSerializable(typeof(Member.Joined))]
[JsonSerializable(typeof(Booking.Booked))]
[JsonSerializable(typeof(Ticket.Issued))]
[JsonSerializable(typeof(ClubRow))]
[JsonSerializable(typeof(ClubRow2))]
[JsonSerializable(typeof(MemberRow))]
[JsonSerializable(typeof(MemberRow2))]
[JsonSerializable(typeof(BookingRow))]
[JsonSerializable(typeof(BookingRow2))]
[JsonSerializable(typeof(TicketRow))]
[JsonSerializable(typeof(TicketRow2))]
public partial class ChainJson : JsonSerializerContext;

/// <summary>
/// An erasure and a retention over a copy of a copy, a count and a date rolled up, each projection in two stored versions, whatever
/// the order of the participants and however quick the other version's runner is.
/// </summary>
[Trait("Category", "Integration")]
public sealed class StoredChainTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly OperationContext _context = OperationContext.Start(Actor.User("alice"), Id<ITenant>.New(), TimeProvider.System);
    private readonly string _schema = postgres.NewSchema();

    private static readonly string[] Tables = ["clubs", "members", "bookings", "tickets"];

    /// <summary>Runs between two participants, as another process would.</summary>
    private sealed class Between(Func<Task> run) : ErasureParticipant
    {
        public override string Name => "between";

        public override async ValueTask Forget(Guid tenant, Guid subject, IReadOnlyList<StreamRef> streams, CancellationToken cancellationToken) => await run();

        public override async ValueTask Deleted(IReadOnlyList<StreamRef> streams, CancellationToken cancellationToken) => await run();
    }

    private async Task<ServiceProvider> Process(int version, bool sourcesFirst = true, Func<Task>? between = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tarol:DataProtection:MasterKey"] = App.MasterKey,
            ["Tarol:Retention:member:Days"] = "1",
        }).Build());
        services.AddLogging();
        var json = new JsonSerializerOptions(ChainJson.Default.Options);
        _ = new TarolBuilder(services, json, new EventCodec(json).Add<Club>().Add<Member>().Add<Booking>().Add<Ticket>())
            .UseNpgsqlStore(postgres.ConnectionString, new NpgsqlStoreOptions { Schema = _schema })
            .UseNpgsqlKeyStore(new NpgsqlKeyStoreOptions { Schema = _schema })
            .UseNpgsqlReadModels(new NpgsqlReadModelOptions { Schema = _schema })
            .AddProjections(p =>
            {
                Action[] add = version == 1
                    ? [() => p.Add<MemberRow>(), () => p.Add<BookingRow>(), () => p.Add<TicketRow>(), () => p.Add<ClubRow>()]
                    : [() => p.Add<MemberRow2>(), () => p.Add<BookingRow2>(), () => p.Add<TicketRow2>(), () => p.Add<ClubRow2>()];
                foreach (var one in sourcesFirst ? add : add.Reverse())
                {
                    one();
                    if (between is not null)
                        p.Services.AddSingleton<ErasureParticipant>(new Between(between));
                }
            })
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
        for (var round = 0; round < 3; round++)                                        // a copy waits for the projection it copies from
            foreach (var host in services.GetServices<ProjectionHost>())
                await host.CatchUp(Ct);
    }

    private Task Run(int version) => Task.Run(async () =>
    {
        await using var process = await Process(version);
    }, Ct);

    private async Task Commit<T>(IServiceProvider services, T aggregate)
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => (await services.GetRequiredService<IAggregateStore>().Append(aggregate, 0, _context, Option.None, Ct)).ToResult().ShouldBe(Result.Success());

    private async Task<string> Rows(string table, int version)
    {
        await using var db = NpgsqlDataSource.Create(postgres.ConnectionString);
        await using var command = db.CreateCommand($"SELECT coalesce(string_agg(doc::text, E'\n' ORDER BY id), '') FROM {_schema}.rm_{table}_v{version}");
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task NothingOfAda()
    {
        foreach (var table in Tables)
            foreach (var version in (int[])[1, 2])
            {
                var rows = await Rows(table, version);
                rows.ShouldNotContain("Ada", Case.Sensitive, $"{table} v{version}");
                rows.ShouldNotContain("2001-02-03", Case.Sensitive, $"{table} v{version}");
            }
    }

    private async Task<(Guid Ada, DateTimeOffset Between)> Seed(IServiceProvider services)
    {
        var club = Club.Open("Chess");
        var ada = Member.Join(club.Id.Value, "Ada", new DateOnly(2001, 2, 3));
        var bob = Member.Join(club.Id.Value, "Bob", new DateOnly(1990, 5, 6));
        await Commit(services, club);
        await Commit(services, ada);
        await Task.Delay(20, Ct);
        var between = TimeProvider.System.GetUtcNow();
        await Task.Delay(20, Ct);
        await Commit(services, bob);
        foreach (var (member, room) in new[] { (ada, "Blue"), (bob, "Red") })
        {
            var booking = Booking.Book(member.Id.Value, room);
            await Commit(services, booking);
            await Commit(services, Ticket.Issue(booking.Id.Value));
        }
        await Project(services);
        foreach (var table in Tables)
            (await Rows(table, 1)).ShouldContain(table == "clubs" ? "2001-02-03" : "Ada");
        return (ada.Id.Value, between);
    }

    private async Task Whole(int version, int members, string rooms)
    {
        var clubs = await Rows("clubs", version);
        clubs.ShouldContain($"\"members\": {members}");
        clubs.ShouldContain("1990-05-06");
        var tickets = await Rows("tickets", version);
        tickets.ShouldContain("Bob");
        foreach (var room in rooms.Split(','))
            tickets.ShouldContain(room);
        tickets.Split('\n').Length.ShouldBe(2);
        (await Rows("bookings", version)).Split('\n').Length.ShouldBe(2);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task An_erasure_reaches_a_copy_of_a_copy_and_a_rolled_up_date_in_every_version(bool sourcesFirst, bool quickRunner)
    {
        await using var old = await Process(1);
        var (ada, _) = await Seed(old);
        await using var current = await Process(2, sourcesFirst, quickRunner ? () => Run(1) : null);

        await current.GetRequiredService<IDataSubjects>().EraseSubject(_context.Tenant.GetValueOrThrow().Value, ada, "operator", Ct);

        await NothingOfAda();
        await Whole(2, 2, "Blue,Red");                                                 // the members that are not personal stay
        await Run(1);                                                                  // a process that still runs version 1
        await NothingOfAda();
        await Whole(1, 2, "Blue,Red");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_retention_leaves_the_rollups_of_the_other_version_right(bool sourcesFirst, bool quickRunner)
    {
        await using var first = await Process(1);
        var (_, between) = await Seed(first);
        await Run(2);                                                                  // the version going live
        await using var old = await Process(1, sourcesFirst, quickRunner ? () => Run(2) : null);

        var retention = old.GetServices<MaintenanceTask>().Single(static t => t.Name == "tarol.retention");
        (await retention.Run(old, between.AddDays(1), Ct)).ShouldBe(1);

        await NothingOfAda();
        await Whole(1, 1, "Blue,Red");
        await Run(2);
        await NothingOfAda();
        await Whole(2, 1, "Blue,Red");
    }
}
