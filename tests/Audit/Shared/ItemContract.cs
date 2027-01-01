using Microsoft.Extensions.Time.Testing;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Audit.Tests;

/// <summary>What the change log says about the items of a list inside an object (<c>[AuditItem]</c>), and that every event leaves a row: the
/// same in memory and in PostgreSQL.</summary>
public abstract class ItemContract
{
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 8, 0, 0, TimeSpan.Zero);
    private static readonly Id<ITenant> Tenant = Id<ITenant>.From(Guid.Parse("0196f000-0000-7000-8000-0000000000aa"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The stores of one test, empty.</summary>
    protected abstract Task<(IAggregateStore Events, IEventFeed Feed, IAuditStore Log)> Stores(EventCodec codec, TimeProvider time);

    /// <summary>A row as the tests compare it.</summary>
    protected readonly record struct Row(AuditKind Kind, string? Item, string? Field, string? Before, string? After, string? Event);

    /// <summary>A form, its events and the log of them.</summary>
    protected sealed class Setup(IAggregateStore events, IEventFeed feed, IAuditStore log, EventCodec codec, FakeTimeProvider time)
    {
        /// <summary>The object of the test.</summary>
        public Form Form { get; } = Form.Open(Id<Form>.New(time), "Extinguisher");

        /// <summary>Raises a change.</summary>
        public Setup Do(Func<Form, Result> change)
        {
            change(Form).ShouldBe(Result.Success());
            return this;
        }

        /// <summary>Commits what was raised, one minute after the last commit.</summary>
        public async Task Commit()
        {
            (await events.Append(Form, Form.Version - Form.UncommittedChanges.Length, OperationContext.Start(Actor.User("anna"), Tenant, time), Option.None, Ct)).IsSuccess.ShouldBeTrue();
            AggregateChanges.Committed(Form);
            time.Advance(TimeSpan.FromMinutes(1));
        }

        /// <summary>Every row of a version of the log that match, newest first.</summary>
        public async Task<List<AuditEntry>> Entries(AuditQuery? query = null, int version = 1)
        {
            var host = new AuditHost(new AuditRegistry { Version = version }.Add<Child>().Add<Form>(), log, feed, codec, null, time);
            for (var tries = 0; ; tries++)
            {
                await host.CatchUp(Ct);
                if (host.Position >= await feed.Head(Ct))                                       // PostgreSQL can hold a commit back for a moment
                    break;
                tries.ShouldBeLessThan(500);
                await Task.Delay(20, Ct);
            }
            var rows = new List<AuditEntry>();
            for (var q = query ?? new AuditQuery(); ;)
            {
                var page = (await AuditLogs.Over(host, null).Query(q, OperationContext.Start(Actor.User("reader"), Tenant, time), Ct)).GetValueOrThrow();
                rows.AddRange(page.Items);
                if (page.Next is null)
                    return rows;
                q = q with { After = page.Next };
            }
        }

        /// <summary><see cref="Entries"/>, oldest first and as the tests compare them; the rows of one commit in the order of <see cref="Row.Field"/>.</summary>
        public async Task<List<Row>> Rows(AuditQuery? query = null, int version = 1)
            => [.. (await Entries(query, version)).OrderBy(static e => e.At).ThenBy(static e => e.Field, StringComparer.Ordinal)
                .Select(static e => new Row(e.Kind, e.Item, e.Field, e.Before, e.After, e.Event))];
    }

    private async Task<Setup> Create()
    {
        var time = new FakeTimeProvider(Start);
        var codec = new EventCodec(AuditJson.Default.Options).Add<Child>().Add<Form>();
        var (events, feed, log) = await Stores(codec, time);
        var s = new Setup(events, feed, log, codec, time);
        await s.Commit();
        return s;
    }

    [Fact]
    public async Task A_field_is_compared_with_itself_and_not_with_the_item_before_it()
    {
        var s = await Create();
        await s.Do(f => f.Define("height", "Height", "cm")).Commit();
        await s.Do(f => f.Define("weight", "Weight")).Commit();
        await s.Do(f => f.Relabel("height", "Height of the handle")).Commit();

        (await s.Rows()).ShouldBe([
            new(AuditKind.Created, null, "title", null, "\"Extinguisher\"", "form.opened"),
            new(AuditKind.Created, "height", "label", null, "\"Height\"", "form.field_defined"),
            new(AuditKind.Created, "height", "unit", null, "\"cm\"", "form.field_defined"),
            new(AuditKind.Created, "weight", "label", null, "\"Weight\"", "form.field_defined"),
            new(AuditKind.Created, "weight", "unit", null, null, "form.field_defined"),
            new(AuditKind.Changed, "height", "label", "\"Height\"", "\"Height of the handle\"", "form.field_relabelled"),
        ]);                                                                                     // the key is no row of its own
    }

    [Fact]
    public async Task Two_items_with_the_same_label_both_have_their_row()
    {
        var s = await Create();
        await s.Do(f => f.Relabel("height", "Size")).Do(f => f.Relabel("width", "Size")).Commit();

        (await s.Entries(new AuditQuery { Field = "label" })).Select(static e => (e.Item, e.Before, e.After))
            .ShouldBe([("height", null, "\"Size\""), ("width", null, "\"Size\"")], ignoreOrder: true);
    }

    [Fact]
    public async Task Every_event_leaves_a_row_also_when_it_repeats_what_was_said_before()
    {
        var s = await Create();
        await s.Do(f => f.Retire(true)).Commit();
        await s.Do(f => f.Retire(false)).Commit();
        await s.Do(f => f.Retire(false)).Commit();
        await s.Do(f => f.Define("height", "Height")).Commit();
        await s.Do(f => f.Hide("height")).Commit();                                             // names the item and nothing else
        await s.Do(f => f.Hide("height")).Commit();
        await s.Do(f => f.Relabel("height", "Height")).Commit();

        (await s.Rows()).Skip(1).ShouldBe([
            new(AuditKind.Changed, null, "retired", null, "true", "form.retired_set"),
            new(AuditKind.Changed, null, "retired", "true", "false", "form.retired_set"),
            new(AuditKind.Changed, null, null, null, null, "form.retired_set"),
            new(AuditKind.Created, "height", "label", null, "\"Height\"", "form.field_defined"),
            new(AuditKind.Created, "height", "unit", null, null, "form.field_defined"),
            new(AuditKind.Changed, "height", null, null, null, "form.field_hidden"),
            new(AuditKind.Changed, "height", null, null, null, "form.field_hidden"),
            new(AuditKind.Changed, "height", null, null, null, "form.field_relabelled"),
        ]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removed_item_is_forgotten_alone_and_its_key_starts_anew(bool oneCommit)
    {
        var s = await Create();
        await s.Do(f => f.Define("height", "Height")).Do(f => f.Define("width", "Width")).Commit();
        await s.Entries();                                                                      // the values are stored
        s.Do(f => f.Drop("height"));
        if (!oneCommit)
        {
            await s.Commit();
            await s.Entries();
        }
        await s.Do(f => f.Relabel("height", "Height")).Commit();
        await s.Entries();
        await s.Do(f => f.Relabel("height", "Tallness")).Do(f => f.Relabel("width", "Wide")).Commit();

        (await s.Rows(new AuditQuery { Item = "height" })).Skip(2).ToList().ShouldBe([
            new(AuditKind.Removed, "height", null, null, null, "form.field_dropped"),
            new(AuditKind.Created, "height", "label", null, "\"Height\"", "form.field_relabelled"),   // not compared with the removed one
            new(AuditKind.Changed, "height", "label", "\"Height\"", "\"Tallness\"", "form.field_relabelled"),
        ]);
        (await s.Rows(new AuditQuery { Item = "width", Kind = AuditKind.Changed })).ShouldBe([
            new(AuditKind.Changed, "width", "label", "\"Width\"", "\"Wide\"", "form.field_relabelled"),
        ]);
    }

    [Fact]
    public async Task A_removed_object_takes_its_items_along()
    {
        var s = await Create();
        await s.Do(f => f.Define("height", "Height")).Commit();
        await s.Entries();
        await s.Do(f => f.Discard()).Commit();
        await s.Entries();
        await s.Do(f => f.Relabel("height", "Height")).Commit();

        (await s.Rows()).TakeLast(2).ShouldBe([
            new(AuditKind.Removed, null, null, null, null, "form.discarded"),
            new(AuditKind.Created, "height", "label", null, "\"Height\"", "form.field_relabelled"),
        ]);
    }

    [Fact]
    public async Task A_removal_of_an_item_can_be_the_first_event_of_its_object()
    {
        var s = await Create();
        await s.Do(f => f.Discard()).Commit();
        await s.Entries();
        await s.Do(f => f.Drop("height")).Commit();
        await s.Entries();
        await s.Do(f => f.Retire(false)).Commit();

        (await s.Rows()).TakeLast(2).ShouldBe([
            new(AuditKind.Removed, "height", null, null, null, "form.field_dropped"),
            new(AuditKind.Changed, null, "retired", null, "false", "form.retired_set"),         // the log knows the object already
        ]);
    }

    [Fact]
    public async Task An_event_that_names_no_item_is_about_the_object_and_a_key_of_two_parts_is_its_json()
    {
        var s = await Create();
        await s.Do(f => f.Relabel(null, "General")).Commit();
        await s.Do(f => f.Place(1, 2, "x")).Do(f => f.Place(2, 1, "x")).Commit();

        (await s.Rows()).Skip(1).ShouldBe([
            new(AuditKind.Changed, null, "label", null, "\"General\"", "form.field_relabelled"),
            new(AuditKind.Created, """{"row":1,"column":2}""", "text", null, "\"x\"", "form.cell_written"),
            new(AuditKind.Created, """{"row":2,"column":1}""", "text", null, "\"x\"", "form.cell_written"),
        ], ignoreOrder: true);
        (await s.Rows(new AuditQuery { Item = """{"row":2,"column":1}""" })).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_key_of_any_length_never_stops_the_log()
    {
        // PostgreSQL finds the last values by an index whose entries hold 2.7 KB
        var s = await Create();
        var random = new Random(1);
        var longKey = new string([.. Enumerable.Range(0, 9000).Select(_ => (char)random.Next('a', 0x2000))]);
        foreach (var key in new[] { longKey, longKey + "b", "a\u001fb", "say \"hi\" \\ é", "" })
        {
            await s.Do(f => f.Relabel(key, "One")).Commit();
            await s.Do(f => f.Relabel(key, "Two")).Commit();
        }

        var rows = (await s.Rows(new AuditQuery { Field = "label" }));
        rows.Select(static r => (r.Kind, r.Before)).ShouldBe(Enumerable.Repeat(new[] { (AuditKind.Created, (string?)null), (AuditKind.Changed, "\"One\"") }, 5).SelectMany(static r => r));
        rows.Select(static r => r.Item).Distinct().ShouldBe([longKey, longKey + "b", "a\u001fb", "say \"hi\" \\ é", ""]);
        (await s.Entries(new AuditQuery { Item = "say \"hi\" \\ é" })).Count.ShouldBe(2);
    }

    [Fact]
    public async Task The_rows_of_an_item_come_page_by_page()
    {
        var s = await Create();
        for (var i = 0; i < 5; i++)
            await s.Do(f => f.Relabel("height", $"Height {i}")).Do(f => f.Relabel("width", $"Width {i}")).Commit();

        var all = await s.Entries();
        var paged = await s.Entries(new AuditQuery { Limit = 2, Target = s.Form.Id.Value, Item = "height" });

        paged.Select(static e => e.After).ShouldBe(["\"Height 4\"", "\"Height 3\"", "\"Height 2\"", "\"Height 1\"", "\"Height 0\""]);
        paged.ShouldBe(all.Where(static e => e.Item == "height"));
        (await s.Entries(new AuditQuery { Limit = 3 })).ShouldBe(all);
        (await s.Entries(new AuditQuery { Item = "Height" })).ShouldBeEmpty();                  // the key as it is written
    }

    [Fact]
    public async Task The_rows_of_one_commit_come_in_the_order_of_its_events()
    {
        var s = await Create();
        for (var i = 0; i < 4; i++)                                                             // many rows, so that no chance sorts them
            await s.Do(f => f.Define($"a{i}", "A", "cm")).Do(f => f.Retire(i % 2 == 0)).Do(f => f.Define($"b{i}", "B", "kg")).Do(f => f.Hide($"a{i}"))
                .Do(f => f.Relabel($"b{i}", "C")).Commit();

        // newest first: the last event on top, and the fields of an event as the event has them
        string?[] expected = [.. Enumerable.Range(0, 4).Reverse().SelectMany(static i => new[]
        {
            $"b{i}.label=\"C\"", $"a{i}.=", $"b{i}.label=\"B\"", $"b{i}.unit=\"kg\"", $".retired={(i % 2 == 0 ? "true" : "false")}", $"a{i}.label=\"A\"", $"a{i}.unit=\"cm\"",
        }), ".title=\"Extinguisher\""];
        var all = await s.Entries();
        all.Select(static e => $"{e.Item}.{e.Field}={e.After}").ShouldBe(expected);
        (await s.Entries(new AuditQuery { Limit = 1 })).ShouldBe(all);                           // a page ends inside a commit
        (await s.Entries(version: 2)).ShouldBe(all);
        all.Select(static e => e.Id).Distinct().Count().ShouldBe(all.Count);
        all.ShouldAllBe(static e => e.Id.Version == 8 && (e.Id.Variant & 0xC) == 8);
    }

    [Fact]
    public async Task A_rebuild_in_one_batch_writes_the_rows_of_many_small_ones()
    {
        var s = await Create();
        Func<Form, Result>[] steps =
        [
            f => f.Hide("height"), f => f.Hide("height"), f => f.Relabel("height", "Height"), f => f.Drop("height"), f => f.Relabel("height", "Height"),
            f => f.Discard(), f => f.Hide("width"), f => f.Retire(true), f => f.Retire(true), f => f.Drop("width"), f => f.Retire(true), f => f.Hide("width"),
            f => f.Discard(), f => f.Drop("height"), f => f.Retire(false),
        ];
        foreach (var step in steps)
        {
            await s.Do(step).Commit();
            await s.Entries();                                                                  // one batch per event
        }

        (await s.Entries(version: 2)).ShouldBe(await s.Entries());                              // ids, kinds and values
        (await s.Entries()).Count.ShouldBe(steps.Length + 1);
    }
}
