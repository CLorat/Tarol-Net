using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Queries;

namespace Tarol.Caching.Tests;

/// <summary>Only declares the events: the tests write batches directly.</summary>
public partial class Team : AggregateRoot<Team>
{
    public sealed record Founded(string Name) : Event;

#pragma warning disable CA1822 // the rows are written by the tests; the aggregate only declares the event
    private void On(Founded e) { }
#pragma warning restore CA1822
}

public partial class Player : AggregateRoot<Player>
{
    public sealed record Joined(Guid Team) : Event;

#pragma warning disable CA1822 // the rows are written by the tests; the aggregate only declares the event
    private void On(Joined e) { }
#pragma warning restore CA1822
}

[Projection("teams")]
public sealed partial record TeamRow(Guid Id, string Name)
{
    [Count<PlayerRow>(nameof(PlayerRow.Team))]
    [Sort] public int Players { get; init; }

    public static TeamRow When(Team.Founded e, RecordedEvent r) => new(r.StreamId, e.Name);
}

[Projection("players")]
public sealed partial record PlayerRow(Guid Id, Guid Team)
{
    public static PlayerRow When(Player.Joined e, RecordedEvent r) => new(r.StreamId, e.Team);
}

/// <summary>A row with rollups (queries.md §23) changes in the batches of another projection: it is never served from the cache.</summary>
public sealed class RollupCacheTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_list_with_rollups_is_read_from_the_store_every_time()
    {
        var models = new InMemoryReadModels();
        var counting = new CountingReadModels(models);
        var cached = new CachedReadModels(counting, new ProjectionPositions(models), new MemoryPageCache(), CachingJson.Default.Options);
        var teams = cached.Store<TeamRow>();
        var team = new RowKey(Lab.TenantA, Guid.CreateVersion7(Lab.Now));
        var start = new GlobalPosition(1, 10);
        (await models.Store<TeamRow>().Write(new ProjectionBatch<TeamRow>([new(team, 1, new TeamRow(team.Id, "Reds"))], GlobalPosition.Start, start,
            ProjectionState.Current), Ct)).ShouldBeTrue();
        (await models.Store<PlayerRow>().Write(new ProjectionBatch<PlayerRow>([], GlobalPosition.Start, start, ProjectionState.Current), Ct)).ShouldBeTrue();
        var query = new ListQuery(Lab.TenantA);
        ((await teams.Search(query, Ct)).GetValueOrThrow().Items.Single().Players).ShouldBe(0);

        // a player signed: the players' batch recomputes the team row; the teams' checkpoint (the cache's stamp) does not move
        var player = new RowKey(Lab.TenantA, Guid.CreateVersion7(Lab.Now));
        (await models.Store<PlayerRow>().Write(new ProjectionBatch<PlayerRow>([new(player, 1, new PlayerRow(player.Id, team.Id))], start,
            new GlobalPosition(2, 20), ProjectionState.Current), Ct)).ShouldBeTrue();

        ((await teams.Search(query, Ct)).GetValueOrThrow().Items.Single().Players).ShouldBe(1);
        counting.Searches.ShouldBe(2);
    }
}
