using Npgsql;
using Tarol.Persistence;
using static Tarol.Queries.Npgsql.IntegrationTests.Setup;

namespace Tarol.Queries.Npgsql.IntegrationTests;

/// <summary>
/// The feed leaves a commit out while an older transaction of the server is open (persistence.md §9): a list is not current
/// before it has the rows of such commits, and it has them soon after the transaction ends (queries.md §35).
/// </summary>
[Trait("Category", "Integration")]
public sealed class HeldBackTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A transaction with an id of its own: every later commit stays out of the feed until it ends.</summary>
    private sealed class OpenTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public static async Task<OpenTransaction> Begin(Postgres postgres)
        {
            var connection = await postgres.DataSource.OpenConnectionAsync(Ct);
            var transaction = await connection.BeginTransactionAsync(Ct);
            await using var command = new NpgsqlCommand("SELECT pg_current_xact_id()::text", connection, transaction);
            await command.ExecuteScalarAsync(Ct);
            return new OpenTransaction(connection, transaction);
        }

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private static Auction Opened(string title) => Auction.Open("ada", title, Postgres.Now.AddDays(1), Postgres.Now);

    [Fact]
    public async Task A_list_is_not_current_while_an_open_transaction_holds_a_commit_back()
    {
        var setup = await postgres.Create();
        var rows = setup.ReadModels.Store<AuctionRow>();
        var host = setup.Host<AuctionRow>();
        (await setup.Store.Head(Ct)).ShouldBe(GlobalPosition.Start);
        await using (await OpenTransaction.Begin(postgres))
        {
            var position = await setup.Commit(Opened("Held back"), TenantA);
            (await setup.Store.Head(Ct)).ShouldBe(position);
            (await setup.Head()).ShouldBe(GlobalPosition.Start);                             // the feed does not show it

            await host.CatchUp(Ct);

            host.State.ShouldBe(ProjectionState.Building);
            (await rows.Checkpoint(Ct)).State.ShouldBe(ProjectionState.Building);                  // a list endpoint answers 503
        }

        await setup.CatchUp(host);

        (await rows.Checkpoint(Ct)).State.ShouldBe(ProjectionState.Current);
        (await rows.Search(Query(TenantA), Ct)).Ok().Items.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_list_becomes_current_although_the_newest_commit_is_always_held_back()
    {
        var setup = await postgres.Create();
        await setup.Seed(3, TenantA);
        using var host = setup.Host<AuctionRow>(new ProjectionOptions { Poll = TimeSpan.FromMilliseconds(5) });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var writes = 0;
        var writing = new TaskCompletionSource();
        var writer = Task.Run(async () =>
        {
            var open = await OpenTransaction.Begin(postgres);
            while (!stop.IsCancellationRequested)
            {
                await setup.Commit(Opened($"Lot {++writes}"), TenantA);
                writing.TrySetResult();
                var next = await OpenTransaction.Begin(postgres);                           // opened before the older one ends
                await open.DisposeAsync();
                open = next;
            }
            await open.DisposeAsync();
        }, Ct);
        await writing.Task.WaitAsync(Ct);

        await host.StartAsync(Ct);
        var current = await host.WaitUntilCurrent(TimeSpan.FromSeconds(30), Ct);
        await stop.CancelAsync();
        await writer;
        await host.StopAsync(Ct);

        current.ShouldBeTrue($"still building at {host.Position} after {writes} commits");
    }

    [Fact]
    public async Task A_list_that_is_rebuilt_in_the_same_process_waits_for_what_is_held_back_again()
    {
        var setup = await postgres.Create();
        await setup.Seed(1, TenantA);
        using var host = setup.Host<AuctionRow>();
        await setup.CatchUp(host);
        host.State.ShouldBe(ProjectionState.Current);
        await postgres.Execute($"UPDATE {setup.Schema}.projections SET tx = '0', pos = 0, state = 'building'");
        var shown = await setup.Commit(Opened("Shown"), TenantA);                           // the write after it finds the checkpoint moved
        while (await setup.Head() < shown)
            await Task.Delay(20, Ct);                                                       // another test's transaction
        await using (await OpenTransaction.Begin(postgres))
        {
            await setup.Commit(Opened("Held back"), TenantA);

            await host.CatchUp(Ct);

            (host.Conflicts, host.Position, host.State).ShouldBe((1, shown, ProjectionState.Building));
        }
        await setup.CatchUp(host);
        host.State.ShouldBe(ProjectionState.Current);
    }

    [Theory]
    [InlineData(true)]                                                                      // a read table
    [InlineData(false)]                                                                     // an SQL projection
    public async Task A_current_checkpoint_is_not_taken_back_to_building(bool rows)
    {
        var setup = await postgres.Create();
        var models = setup.ReadModels;
        var table = models.Store<AuctionRow>();
        var totals = new HostingTests.SellerTotals(setup.Schema);
        await (rows ? table.Prepare(Ct) : models.Prepare(totals, Ct));

        (await Write(ProjectionState.Building)).ShouldBeTrue();
        (await Write(ProjectionState.Current)).ShouldBeTrue();
        (await Write(ProjectionState.Building)).ShouldBeFalse();
        (await Write(ProjectionState.Current)).ShouldBeTrue();

        (await (rows ? table.Checkpoint(Ct) : models.Checkpoint(totals, Ct))).State.ShouldBe(ProjectionState.Current);

        async Task<bool> Write(ProjectionState state) => rows
            ? await table.Write(new ProjectionBatch<AuctionRow>([], GlobalPosition.Start, GlobalPosition.Start, state), Ct)
            : (await models.Write(totals, [], GlobalPosition.Start, GlobalPosition.Start, state, Ct)).Written;
    }

    [Fact]
    public async Task A_current_list_has_the_row_soon_after_the_transaction_ended()
    {
        var setup = await postgres.Create(notifyFeed: true);
        await setup.Seed(1, TenantA);
        await using var signal = new NpgsqlFeedSignal(postgres.DataSource, setup.Store.FeedChannel);
        using var host = setup.Host<AuctionRow>(new ProjectionOptions { Poll = TimeSpan.FromMinutes(5) }, signal);
        await host.StartAsync(Ct);
        (await host.WaitUntilCurrent(TimeSpan.FromSeconds(30), Ct)).ShouldBeTrue();

        for (var i = 0; i < 3; i++)
        {
            GlobalPosition position;
            await using (await OpenTransaction.Begin(postgres))
            {
                position = await setup.Commit(Opened($"Held back {i}"), TenantA);
                (await host.WaitFor(position, TimeSpan.FromMilliseconds(100), Ct)).ShouldBeFalse();
            }
            (await host.WaitFor(position, TimeSpan.FromSeconds(30), Ct)).ShouldBeTrue();     // the poll is five minutes away
            host.State.ShouldBe(ProjectionState.Current);
        }
        await host.StopAsync(Ct);
    }
}
