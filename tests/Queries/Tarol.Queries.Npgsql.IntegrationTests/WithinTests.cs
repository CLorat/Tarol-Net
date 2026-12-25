using System.Globalization;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using static Tarol.Queries.Npgsql.IntegrationTests.Setup;

namespace Tarol.Queries.Npgsql.IntegrationTests;

// Tarol Atlas suggestion 45 in PostgreSQL (queries.md §27): a deck (space) earns the highest grade of the decks inside it, a max
// within a hierarchy of its own projection, walked with a recursive query. Types of their own: the rollup registry is per row type.

public partial class Deck : AggregateRoot<Deck>
{
    public static Deck Create(string name, Guid? parent = null)
    {
        var deck = new Deck(Id<Deck>.New(Postgres.Now));
        deck.Raise(new Created(name, parent));
        return deck;
    }

    public Result Move(Guid? parent) => Raise(new Moved(parent));

    public Result Retire() => Raise(new Retired());

    public sealed record Created(string Name, Guid? Parent) : Event;

    public sealed record Moved(Guid? Parent) : Event;

    public sealed record Retired : Event;

#pragma warning disable CA1822 // the deck decides nothing; its events still need their On handlers
    private void On(Created e) { }

    private void On(Moved e) { }

    private void On(Retired e) { }
#pragma warning restore CA1822
}

public partial class Post : AggregateRoot<Post>
{
    public static Post Create(Guid deck, Grade grade, DateOnly due, params Guid[] shared)
    {
        var post = new Post(Id<Post>.New(Postgres.Now));
        post.Raise(new Created(deck, grade, due, shared));
        return post;
    }

    public Result Rate(Grade grade) => Raise(new Rated(grade));

    public Result Move(Guid deck) => Raise(new Moved(deck));

    public Result Close() => Raise(new Closed());

    public sealed record Created(Guid Deck, Grade Grade, DateOnly Due, Guid[] Shared) : Event;

    public sealed record Rated(Grade Grade) : Event;

    public sealed record Moved(Guid Deck) : Event;

    public sealed record Closed : Event;

#pragma warning disable CA1822 // the post decides nothing; its events still need their On handlers
    private void On(Created e) { }

    private void On(Rated e) { }

    private void On(Moved e) { }

    private void On(Closed e) { }
#pragma warning restore CA1822
}

[Projection("posts")]
public sealed partial record PostRow(Guid Id, Guid Deck, Grade Grade, DateOnly Due, IReadOnlyList<Guid> Shared, bool IsOpen)
{
    public static PostRow When(Post.Created e, RecordedEvent r) => new(r.StreamId, e.Deck, e.Grade, e.Due, e.Shared, true);

    public PostRow When(Post.Rated e) => this with { Grade = e.Grade };

    public PostRow When(Post.Moved e) => this with { Deck = e.Deck };

    public PostRow When(Post.Closed e) => this with { IsOpen = false };
}

[Projection("decks")]
public sealed partial record DeckRow(Guid Id, [Sort] string Name, Guid? Parent, bool IsActive)
{
    [Max<PostRow>(nameof(PostRow.Deck), nameof(PostRow.Grade), Where = nameof(PostRow.IsOpen), Within = nameof(Parent), WithinWhere = nameof(IsActive))]
    public Grade? Grade { get; init; }

    [Max<PostRow>(nameof(PostRow.Deck), nameof(PostRow.Grade), Where = nameof(PostRow.IsOpen))]
    public Grade? Own { get; init; }

    [Min<PostRow>(nameof(PostRow.Deck), nameof(PostRow.Due), Within = nameof(Parent))]
    public DateOnly? NextDue { get; init; }

    [Max<PostRow>(nameof(PostRow.Shared), nameof(PostRow.Grade), Within = nameof(Parent), WithinWhere = nameof(IsActive))]
    public Grade? Shared { get; init; }

    public static DeckRow When(Deck.Created e, RecordedEvent r) => new(r.StreamId, e.Name, e.Parent, true);

    public DeckRow When(Deck.Moved e) => this with { Parent = e.Parent };

    public DeckRow When(Deck.Retired e) => this with { IsActive = false };
}

/// <summary>A max or min within a hierarchy computed in PostgreSQL: the cases of the in-memory WithinTests, and rebuilds against incremental updates.</summary>
[Trait("Category", "Integration")]
public sealed class WithinTests(Postgres postgres)
{
    private static readonly DateOnly Day = new(2027, 3, 1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Base(Setup setup, NpgsqlReadModels models, ProjectionOptions? options = null)
    {
        public Setup Setup { get; } = setup;

        public NpgsqlReadModels Models { get; } = models;

        public ProjectionHost<PostRow> Posts { get; } = new(setup.Store, models.Store<PostRow>(), options);

        public ProjectionHost<DeckRow> Decks { get; } = new(setup.Store, models.Store<DeckRow>(), options);

        public async Task<Base> Given<T>(params T[] aggregates)
            where T : AggregateRoot<T>, IAggregateRoot<T>
        {
            foreach (var aggregate in aggregates)
                await Setup.Commit(aggregate, TenantA);
            return this;
        }

        public async Task CatchUp()
        {
            for (var round = 0; round < 2; round++)
                foreach (var host in new ProjectionHost[] { Posts, Decks })
                    await Setup.CatchUp(host);
        }

        public async Task<DeckRow> Row(Deck deck) => (await Models.Store<DeckRow>().Find(new RowKey(TenantA.Value, deck.Id.Value), Ct)).ShouldNotBeNull().Row;

        public async Task<string> Shown(Deck deck) => WithinTests.Shown(await Row(deck));
    }

    /// <summary>campus ⊃ hall ⊃ floor ⊃ room, and annex ⊃ shed beside the campus.</summary>
    private sealed record Tree(Deck Campus, Deck Hall, Deck Floor, Deck Room, Deck Annex, Deck Shed)
    {
        public static Tree Create()
        {
            var campus = Deck.Create("campus");
            var hall = Deck.Create("hall", campus.Id.Value);
            var floor = Deck.Create("floor", hall.Id.Value);
            var room = Deck.Create("room", floor.Id.Value);
            var annex = Deck.Create("annex");
            return new Tree(campus, hall, floor, room, annex, Deck.Create("shed", annex.Id.Value));
        }

        public Deck[] All => [Campus, Hall, Floor, Room, Annex, Shed];
    }

    [Fact]
    public async Task A_deck_earns_the_highest_grade_of_the_decks_inside_it_in_SQL()
    {
        var setup = await postgres.Create();
        var site = new Base(setup, setup.ReadModels);
        var tree = Tree.Create();
        await site.Given(tree.All);
        await site.Given(Post.Create(tree.Room.Id.Value, Grade.Confidential, Day), Post.Create(tree.Hall.Id.Value, Grade.Internal, Day.AddDays(5)));
        await site.CatchUp();

        (await site.Shown(tree.Campus)).ShouldBe("campus: grade=Confidential own=null due=2027-03-01 shared=null");
        (await site.Shown(tree.Hall)).ShouldBe("hall: grade=Confidential own=Internal due=2027-03-01 shared=null");
        (await site.Shown(tree.Room)).ShouldBe("room: grade=Confidential own=Confidential due=2027-03-01 shared=null");
        (await site.Shown(tree.Annex)).ShouldBe("annex: grade=null own=null due=null shared=null");
        var table = $"{setup.Schema}.rm_decks_v1";
        (await postgres.Scalar($"SELECT count(*) FROM {table} WHERE grade = 2 AND (doc->>'grade') = '2' AND next_due = '2027-03-01' AND own IS NULL AND name = 'campus'"))
            .ShouldBe(1L);                                                                          // column and document agree
        (await postgres.Scalar($"SELECT count(*) FROM pg_indexes WHERE schemaname = '{setup.Schema}' AND indexname = 'rm_decks_v1_within_parent'")).ShouldBe(1L);
    }

    [Fact]
    public async Task A_post_rerated_moved_or_closed_deep_down_recomputes_every_deck_above_in_SQL()
    {
        var setup = await postgres.Create();
        var site = new Base(setup, setup.ReadModels);
        var tree = Tree.Create();
        var post = Post.Create(tree.Room.Id.Value, Grade.Internal, Day);
        await site.Given(tree.All);
        await site.Given(post);
        await site.CatchUp();

        post.Rate(Grade.TopSecret).IsSuccess.ShouldBeTrue();
        await site.Given(post);
        await site.CatchUp();
        foreach (var deck in tree.All.Take(4))
            (await site.Row(deck)).Grade.ShouldBe(Grade.TopSecret);

        post.Move(tree.Shed.Id.Value).IsSuccess.ShouldBeTrue();
        await site.Given(post);
        await site.CatchUp();
        foreach (var deck in tree.All.Take(4))
            (await site.Row(deck)).Grade.ShouldBeNull();
        (await site.Row(tree.Annex)).Grade.ShouldBe(Grade.TopSecret);

        post.Close().IsSuccess.ShouldBeTrue();
        await site.Given(post);
        await site.CatchUp();
        (await site.Row(tree.Annex)).Grade.ShouldBeNull();
        (await site.Row(tree.Annex)).NextDue.ShouldBe(Day);
    }

    [Fact]
    public async Task Moving_and_retiring_a_deck_recompute_its_old_and_its_new_chain_in_SQL()
    {
        var setup = await postgres.Create();
        var site = new Base(setup, setup.ReadModels);
        var tree = Tree.Create();
        await site.Given(tree.All);
        await site.Given(Post.Create(tree.Room.Id.Value, Grade.Confidential, Day));
        await site.CatchUp();

        tree.Floor.Move(tree.Shed.Id.Value).IsSuccess.ShouldBeTrue();
        await site.Given(tree.Floor);
        await site.CatchUp();
        (await site.Row(tree.Campus)).Grade.ShouldBeNull();
        (await site.Row(tree.Annex)).Grade.ShouldBe(Grade.Confidential);

        tree.Shed.Retire().IsSuccess.ShouldBeTrue();                                                // WithinWhere: not entered any more
        await site.Given(tree.Shed);
        await site.CatchUp();
        (await site.Shown(tree.Annex)).ShouldBe("annex: grade=null own=null due=2027-03-01 shared=null");
        (await site.Row(tree.Shed)).Grade.ShouldBe(Grade.Confidential);                            // the row itself always counts
    }

    [Fact]
    public async Task A_loop_in_the_hierarchy_ends_in_SQL()
    {
        var setup = await postgres.Create();
        var site = new Base(setup, setup.ReadModels);
        var (a, b, self) = (Deck.Create("a"), Deck.Create("b"), Deck.Create("self"));
        await site.Given(a, b, self);
        await site.Given(Post.Create(a.Id.Value, Grade.Internal, Day), Post.Create(b.Id.Value, Grade.Confidential, Day));
        await site.CatchUp();
        a.Move(b.Id.Value).IsSuccess.ShouldBeTrue();
        b.Move(a.Id.Value).IsSuccess.ShouldBeTrue();
        self.Move(self.Id.Value).IsSuccess.ShouldBeTrue();
        await site.Given(a, b, self);
        await site.CatchUp();

        (await site.Row(a)).Grade.ShouldBe(Grade.Confidential);
        (await site.Row(b)).Grade.ShouldBe(Grade.Confidential);
        (await site.Row(self)).Grade.ShouldBeNull();
    }

    [Fact]
    public async Task A_deck_inside_one_not_written_yet_and_a_list_reference_below_in_SQL()
    {
        var setup = await postgres.Create();
        var site = new Base(setup, setup.ReadModels);
        var outer = Deck.Create("outer");
        var inner = Deck.Create("inner", outer.Id.Value);
        await site.Given(inner);
        await site.Given(Post.Create(Guid.CreateVersion7(), Grade.TopSecret, Day, inner.Id.Value), Post.Create(inner.Id.Value, Grade.Internal, Day));
        await site.CatchUp();

        await site.Given(outer);
        await site.CatchUp();

        (await site.Shown(outer)).ShouldBe("outer: grade=Internal own=null due=2027-03-01 shared=TopSecret");
    }

    [Fact]
    public async Task Removing_a_deck_row_recomputes_the_decks_above_it_in_SQL()
    {
        var setup = await postgres.Create();
        var site = new Base(setup, setup.ReadModels);
        var tree = Tree.Create();
        await site.Given(tree.All);
        await site.Given(Post.Create(tree.Room.Id.Value, Grade.Confidential, Day));
        await site.CatchUp();

        (await setup.ReadModels.Store<DeckRow>().Remove([new RowKey(TenantA.Value, tree.Floor.Id.Value)], Ct)).ShouldBe(1);

        (await site.Row(tree.Hall)).Grade.ShouldBeNull();
        (await site.Row(tree.Campus)).Grade.ShouldBeNull();
        (await site.Row(tree.Room)).Grade.ShouldBe(Grade.Confidential);
    }

    [Fact]
    public async Task The_grade_within_filters_and_ranges_in_SQL()
    {
        var setup = await postgres.Create();
        var site = new Base(setup, setup.ReadModels);
        var tree = Tree.Create();
        await site.Given(tree.All);
        await site.Given(Post.Create(tree.Room.Id.Value, Grade.Confidential, Day), Post.Create(tree.Shed.Id.Value, Grade.Internal, Day));
        await site.CatchUp();
        var store = setup.ReadModels.Store<DeckRow>();

        (await store.All(Query(TenantA) with { Filters = [new ColumnFilter("grade", Grade.Confidential)], Sort = "name" })).Select(r => r.Name)
            .ShouldBe(["campus", "floor", "hall", "room"]);
        (await store.All(Query(TenantA) with { Ranges = [new RangeFilter("grade", RangeBound.AtLeast, Grade.Internal)], Sort = "name" })).Select(r => r.Name)
            .ShouldBe(["annex", "campus", "floor", "hall", "room", "shed"]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task Rebuilding_the_decks_alone_gives_the_rows_of_the_incremental_updates_in_SQL(int batch)
    {
        var setup = await postgres.Create();
        await History(setup);

        var rebuild = new Base(setup, new NpgsqlReadModels(postgres.DataSource, Postgres.Json, setup.Schema + "_r"), new ProjectionOptions { Batch = batch });
        await setup.CatchUp(rebuild.Posts);
        await setup.CatchUp(rebuild.Decks);

        (await Rows(rebuild.Models)).ShouldBe(await Rows(setup.ReadModels));
        (await setup.ReadModels.Store<DeckRow>().All(Query(TenantA))).Count(r => r.Grade != r.Own).ShouldBeGreaterThan(1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task Rebuilding_the_posts_alone_gives_the_rows_of_the_incremental_updates_in_SQL(int batch)
    {
        var setup = await postgres.Create();
        await History(setup);

        var rebuild = new Base(setup, new NpgsqlReadModels(postgres.DataSource, Postgres.Json, setup.Schema + "_r"), new ProjectionOptions { Batch = batch });
        await setup.CatchUp(rebuild.Decks);
        (await rebuild.Models.Store<DeckRow>().All(Query(TenantA))).ShouldAllBe(r => r.Grade == null);
        await setup.CatchUp(rebuild.Posts);

        (await Rows(rebuild.Models)).ShouldBe(await Rows(setup.ReadModels));
    }

    [Fact]
    public async Task A_long_chain_costs_its_length_not_its_square()
    {
        const int Length = 2500;
        var setup = await postgres.Create();
        var site = new Base(setup, setup.ReadModels, new ProjectionOptions { Batch = 1000 });
        var chain = new List<Deck>(Length);
        for (var i = 0; i < Length; i++)
            chain.Add(Deck.Create($"d{i}", i == 0 ? null : chain[^1].Id.Value));
        await site.Given(chain.ToArray());
        await site.Given(Post.Create(chain[^1].Id.Value, Grade.Internal, Day, chain[^1].Id.Value));
        await site.CatchUp();
        await site.Given(Post.Create(chain[^1].Id.Value, Grade.TopSecret, Day.AddDays(-1), chain[^1].Id.Value));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await site.CatchUp();
        watch.Stop();

        (await site.Shown(chain[0])).ShouldBe("d0: grade=TopSecret own=null due=2027-02-28 shared=TopSecret");
        TestContext.Current.SendDiagnosticMessage($"one post below {Length} decks: {watch.ElapsedMilliseconds} ms");
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(15));                                  // a walk per deck above took a minute
    }

    /// <summary>
    /// The rollups of random forests (deep chains, loops, retired rows, moves) after every batch of changes, against the definition
    /// computed naively: for each row a walk of its own through everything below it (§32: the store visits each row once).
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Random_forests_give_the_values_of_a_walk_per_row(int seed)
    {
#pragma warning disable CA5394 // a seeded test, not security
        var random = new Random(seed);
        var decks = new List<Deck>();
        var posts = new List<Post>();
        var setup = await postgres.Create();
        var site = new Base(setup, setup.ReadModels, new ProjectionOptions { Batch = 7 });
        Guid Any() => decks[random.Next(decks.Count)].Id.Value;
        for (var i = 0; i < 60; i++)
        {
            // every other row below the one before it, so there are chains, not only bushes
            Guid? parent = i == 0 || random.Next(8) == 0 ? null : random.Next(2) == 0 ? decks[^1].Id.Value : Any();
            decks.Add(Deck.Create($"z{i}", parent));
        }
        for (var i = 0; i < 40; i++)
            posts.Add(Post.Create(Any(), (Grade)random.Next(4), Day.AddDays(random.Next(300)), [.. Enumerable.Range(0, random.Next(3)).Select(_ => Any())]));
        await site.Given(decks.ToArray());
        await site.Given(posts.ToArray());
        await site.CatchUp();
        await Check();

        for (var round = 0; round < 6; round++)
        {
            foreach (var row in decks.Where(_ => random.Next(6) == 0).ToList())
            {
                if (random.Next(5) == 0)
                    row.Retire().IsSuccess.ShouldBeTrue();
                else
                    row.Move(random.Next(10) == 0 ? null : Any()).IsSuccess.ShouldBeTrue();            // also below itself: loops
            }
            foreach (var row in posts.Where(_ => random.Next(6) == 0).ToList())
            {
                switch (random.Next(3))
                {
                    case 0:
                        row.Move(Any()).IsSuccess.ShouldBeTrue();
                        break;
                    case 1:
                        row.Rate((Grade)random.Next(4)).IsSuccess.ShouldBeTrue();
                        break;
                    default:
                        row.Close().IsSuccess.ShouldBeTrue();
                        break;
                }
            }
            await site.Given(decks.Where(static d => !d.UncommittedChanges.IsEmpty).ToArray());
            await site.Given(posts.Where(static p => !p.UncommittedChanges.IsEmpty).ToArray());
            await site.CatchUp();
            await Check();
        }
#pragma warning restore CA5394

        async Task Check()
        {
            var rows = await setup.ReadModels.Store<DeckRow>().All(Query(TenantA));
            var read = await setup.ReadModels.Store<PostRow>().All(Query(TenantA));
            foreach (var row in rows)
            {
                var active = Below(row.Id, rows.Where(static r => r.IsActive));
                var all = Below(row.Id, rows);
                row.Grade.ShouldBe(read.Where(w => w.IsOpen && active.Contains(w.Deck)).Max(static w => (Grade?)w.Grade));
                row.NextDue.ShouldBe(read.Where(w => all.Contains(w.Deck)).Min(static w => (DateOnly?)w.Due));
                row.Shared.ShouldBe(read.Where(w => w.Shared.Any(active.Contains)).Max(static w => (Grade?)w.Grade));
            }
        }

        static HashSet<Guid> Below(Guid root, IEnumerable<DeckRow> entered)
        {
            var inside = entered.ToLookup(static r => r.Parent);
            var below = new HashSet<Guid> { root };
            var queue = new Queue<Guid>([root]);
            while (queue.TryDequeue(out var id))
                foreach (var row in inside[id])
                    if (below.Add(row.Id))
                        queue.Enqueue(row.Id);
            return below;
        }
    }

    /// <summary>A tree with posts, then a deck moved, one retired, a loop made, posts moved and closed: every host current, small batches.</summary>
    private static async Task History(Setup setup)
    {
        var site = new Base(setup, setup.ReadModels, new ProjectionOptions { Batch = 2 });
        var tree = Tree.Create();
        var posts = new[] { (tree.Room, Grade.Confidential), (tree.Hall, Grade.Internal), (tree.Shed, Grade.TopSecret), (tree.Floor, Grade.Open) }
            .Select((p, i) => Post.Create(p.Item1.Id.Value, p.Item2, Day.AddDays(i), tree.Annex.Id.Value)).ToArray();
        await site.Given(posts[0]);
        await site.Given(tree.Room, tree.Shed);
        await site.Given(tree.All.Except([tree.Room, tree.Shed]).ToArray());
        await site.Given(posts.Skip(1).ToArray());
        await site.CatchUp();
        tree.Floor.Move(tree.Shed.Id.Value).IsSuccess.ShouldBeTrue();
        tree.Hall.Retire().IsSuccess.ShouldBeTrue();
        tree.Annex.Move(tree.Floor.Id.Value).IsSuccess.ShouldBeTrue();                              // annex ⊃ shed ⊃ floor ⊃ annex
        posts[2].Move(tree.Campus.Id.Value).IsSuccess.ShouldBeTrue();
        posts[3].Close().IsSuccess.ShouldBeTrue();
        await site.Given(tree.Floor, tree.Hall, tree.Annex);
        await site.Given(posts[2], posts[3]);
        await site.CatchUp();
    }

    private static string Shown(DeckRow row)
        => $"{row.Name}: grade={Text(row.Grade)} own={Text(row.Own)} due={row.NextDue?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "null"} shared={Text(row.Shared)}";

    private static Task<List<string>> Rows(NpgsqlReadModels models) => Rows<DeckRow>(models);

    private static async Task<List<string>> Rows<TRow>(NpgsqlReadModels models)
        where TRow : class, IProjection<TRow>
    {
        var rows = new List<string>();
        foreach (var row in await models.Store<TRow>().All(Query(TenantA)))
            rows.Add(string.Join("; ", TRow.Columns.Select(c => $"{c.Name}={Text(c.Value(row))}")));
        rows.Sort(StringComparer.Ordinal);
        return rows;
    }

    private static string Text(object? value) => value is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : value?.ToString() ?? "null";
}
