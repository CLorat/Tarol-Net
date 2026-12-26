using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Time.Testing;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence.Contract;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Npgsql.IntegrationTests;

/// <summary>The job rows contract on PostgreSQL, a schema per test.</summary>
[Trait("Category", "Integration")]
public sealed class NpgsqlJobRowsContractTests(Postgres postgres) : JobRowsContract
{
    protected override async Task<IJobRows> Create(TimeProvider time, TimeProvider? infrastructure = null)
        => (await postgres.IsolatedStore(time, (IOutboxReactions?)null, infrastructure: infrastructure)).Jobs;
}

/// <summary>The job-rows contract on upgraded version 1 schemas.</summary>
[Trait("Category", "Integration")]
public sealed class UpgradedJobRowsContractTests(Postgres postgres) : JobRowsContract
{
    protected override async Task<IJobRows> Create(TimeProvider time, TimeProvider? infrastructure = null)
        => (await postgres.UpgradedIsolatedStore(time, infrastructure: infrastructure)).Jobs;
}

/// <summary>The users directory contract on PostgreSQL (S-15, table user_names of schema version 6), a schema per test.</summary>
[Trait("Category", "Integration")]
public sealed class NpgsqlUserNamesContractTests(Postgres postgres) : UserNamesContract
{
    protected override async Task<IUserNames> Create() => (await postgres.IsolatedStore(TimeProvider.System, (IOutboxReactions?)null)).Users;
}

/// <summary>The users directory contract on upgraded version 1 schemas (version 6 adds user_names).</summary>
[Trait("Category", "Integration")]
public sealed class UpgradedUserNamesContractTests(Postgres postgres) : UserNamesContract
{
    protected override async Task<IUserNames> Create() => (await postgres.UpgradedIsolatedStore(TimeProvider.System)).Users;
}

/// <summary>One-time codes on PostgreSQL (schema version 10).</summary>
[Trait("Category", "Integration")]
public sealed class NpgsqlSignInCodesContractTests(Postgres postgres) : SignInCodesContract
{
    protected override async Task<ISignInCodes> Create() => (await postgres.IsolatedStore(TimeProvider.System, (IOutboxReactions?)null)).SignInCodes;
}

/// <summary>Settings on PostgreSQL (schema version 10), with their audit.</summary>
[Trait("Category", "Integration")]
public sealed class NpgsqlSettingStoreContractTests(Postgres postgres) : SettingStoreContract
{
    protected override async Task<ISettingStore> Create() => (await postgres.IsolatedStore(TimeProvider.System, (IOutboxReactions?)null)).Settings;

    [Fact]
    public async Task Every_change_is_audited_with_what_it_was_and_a_secret_without()
    {
        var store = await postgres.IsolatedStore(TimeProvider.System, (IOutboxReactions?)null);
        var secrets = new HashSet<string> { "T:Mail:Password" };
        await store.Settings.Save(Of(("T:Users:Days", "365"), ("T:Mail:Password", "tdp1.one")), secrets, "ida", Ct);
        await store.Settings.Save(Of(("T:Users:Days", "365")), secrets, "ivo", Ct);                 // nothing changes: no row
        await store.Settings.Save(Of(("T:Users:Days", "30")), secrets, "ivo", Ct);
        await store.Settings.Save(Of(("T:Users:Days", null), ("T:Mail:Password", null)), secrets, "ida", Ct);

        var audit = (string)(await postgres.Scalar(
            $"SELECT string_agg(concat_ws(' ', actor, action, target, coalesce(detail->>'from', '-'), coalesce(detail->>'to', '-')), E'\n' ORDER BY id) FROM {store.Schema}.operations_audit"))!;
        audit.Split('\n').ShouldBe([
            "ida setting T:Users:Days - 365", "ida setting T:Mail:Password - -", "ivo setting T:Users:Days 365 30",
            "ida setting T:Users:Days 30 -", "ida setting T:Mail:Password - -"]);
    }
}

/// <summary>The users directory contract with sealed profiles, and what is left of a forgotten user.</summary>
[Trait("Category", "Integration")]
public sealed class SealedUserNamesContractTests(Postgres postgres) : UserNamesContract
{
    protected override async Task<IUserNames> Create() => (await postgres.SealedIsolatedStore(TimeProvider.System, Postgres.Codec())).Users;

    [Fact]
    public async Task A_profile_is_sealed_and_a_forgotten_user_has_no_key_for_a_copy_of_their_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await postgres.SealedIsolatedStore(TimeProvider.System, Postgres.Codec());
        var table = store.Schema + ".user_names";
        await store.Users.Record(Option.None, new UserProfile("ada") { Name = "Ada Lovelace", Email = "ada@example.com" }, ct);
        await store.Users.Record(Option.None, new UserProfile("bob") { Name = "Bob" }, ct);
        var row = (string)(await postgres.Scalar($"SELECT row_to_json(u)::text FROM {table} u WHERE id = 'ada'"))!;
        row.ShouldNotContain("Lovelace");
        row.ShouldNotContain("example.com");
        await postgres.Execute($"CREATE TABLE {table}_backup AS SELECT * FROM {table}");

        await postgres.Execute($"UPDATE {table} SET seen_at = now() - interval '400 days' WHERE id = 'ada'");
        (await store.Users.ForgetUnseen(TimeProvider.System.GetUtcNow().AddDays(-365), 100, ct)).ShouldBe(1);
        await postgres.Execute($"INSERT INTO {table} SELECT * FROM {table}_backup WHERE id = 'ada'");

        (await store.Users.Find(Option.None, ["ada", "bob"], ct)).ShouldBe([new UserName("bob", "Bob")]);
        await store.Users.Record(Option.None, "ada", "Ada again", ct);                          // she comes back: another key
        (await store.Users.Find(Option.None, ["ada"], ct)).ShouldBe([new UserName("ada", "Ada again")]);
        await postgres.Execute($"UPDATE {table} SET profile = (SELECT profile FROM {table} WHERE id = 'bob'), subject = (SELECT subject FROM {table} WHERE id = 'bob') WHERE id = 'ada'");
        (await store.Users.Find(Option.None, ["ada"], ct)).ShouldBeEmpty();                     // another user's profile is not shown as hers
    }

    [Fact]
    public async Task A_plain_name_of_an_earlier_version_is_shown_and_sealed_with_the_next_sign_in()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await postgres.SealedIsolatedStore(TimeProvider.System, Postgres.Codec());
        await postgres.Execute($"INSERT INTO {store.Schema}.user_names (tenant, id, name, updated_at) VALUES ('{Guid.Empty}', 'ada', 'Ada', now())");

        (await store.Users.Find(Option.None, ["ada"], ct)).ShouldBe([new UserName("ada", "Ada")]);
        await store.Users.Record(Option.None, "ada", "Ada", ct);

        (await postgres.Scalar($"SELECT name FROM {store.Schema}.user_names")).ShouldBe("ada");
        (await store.Users.Find(Option.None, ["ada"], ct)).ShouldBe([new UserName("ada", "Ada")]);
    }
}

/// <summary>What only the PostgreSQL rows can show: racing claimers, the stored precision, crashes, concurrent syncs.</summary>
[Trait("Category", "Integration")]
public sealed class NpgsqlJobRowsTests(Postgres postgres)
{
    private static readonly DateTimeOffset Start = new(2026, 11, 16, 1, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_script_creates_the_job_tables_once()
    {
        var store = await postgres.IsolatedStore(TimeProvider.System);

        await store.EnsureSchema(Ct);                                                  // idempotent

        (await postgres.Scalar($"SELECT count(*) FROM information_schema.tables WHERE table_schema = '{store.Schema}' AND table_name IN ('jobs', 'jobs_dead')"))
            .ShouldBe(2L);
        (await postgres.Scalar($"SELECT count(*) FROM pg_indexes WHERE schemaname = '{store.Schema}' AND indexname IN ('jobs_due', 'jobs_dead_redrive')"))
            .ShouldBe(2L);
    }

    [Fact]
    public async Task Racing_claimers_get_one_row_each_and_never_the_same()
    {
        var time = new FakeTimeProvider(Start);
        var rows = (await postgres.IsolatedStore(time)).Jobs;
        _ = await rows.Sync([.. Enumerable.Range(0, 5).Select(i => new JobSchedule("Job" + i, Option.None, "s", true, Start))], Ct);

        var claims = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => rows.Claim(Lease, Ct), Ct)));

        var won = claims.Where(c => c.TryGetValue(out JobRow? _)).Select(c => c.GetValueOrThrow().Name).ToList();
        won.Count.ShouldBe(5);
        won.Distinct(StringComparer.Ordinal).Count().ShouldBe(5);
    }

    [Fact]
    public async Task A_whole_second_cursor_reads_back_unchanged_and_a_finer_one_is_refused()
    {
        var time = new FakeTimeProvider(Start);
        var store = await postgres.IsolatedStore(time);
        var at = new DateTimeOffset(2026, 11, 16, 0, 59, 59, TimeSpan.Zero);
        _ = await store.Jobs.Sync([new JobSchedule("Nightly", Option.None, "s", true, at)], Ct);
        var row = (await store.Jobs.Claim(Lease, Ct)).GetValueOrThrow();

        row.NextAt.UtcTicks.ShouldBe(at.UtcTicks);
        var key = row.NextAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        key.ShouldBe(at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));       // the key text of the cursor read back is the occurrence's
        (await postgres.Scalar($"SELECT next_at = '2026-11-16T00:59:59Z'::timestamptz FROM {store.Schema}.jobs")).ShouldBe(true);
        // the probe's failure (jobs.md §5 item 1): 100 ns ticks are lost by timestamptz, so the store refuses them
        await Should.ThrowAsync<ArgumentException>(() => store.Jobs.Move(row, at.AddTicks(1793033), Ct));
    }

    [Fact]
    public async Task A_crash_between_the_commit_and_the_move_replays_the_key()
    {
        var time = new FakeTimeProvider(Start);
        var store = await postgres.IsolatedStore(time);
        _ = await store.Jobs.Sync([new JobSchedule("Nightly", Option.None, "s", true, Start)], Ct);
        var first = (await store.Jobs.Claim(Lease, Ct)).GetValueOrThrow();
        var key = new IdempotencyKey(Option.None, "job:Nightly", first.Occurrence.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        var context = OperationContext.Start(Actor.System("Jobs.Nightly"), Option.None, time);
        (await store.Append(Member.Join(Id<Member>.New(), "a"), 0, context, key, Ct)).IsSuccess.ShouldBeTrue();
        // the worker dies here: no Move, no Advance

        time.Advance(Lease);
        var second = (await store.Jobs.Claim(Lease, Ct)).GetValueOrThrow();

        second.Occurrence.ShouldBe(first.Occurrence);                                  // the cursor did not move
        (await store.Seen(key, Ct)).TryGetValue(out StoredOutcome _).ShouldBeTrue();   // the runner replays instead of committing
        (await store.Append(Member.Join(Id<Member>.New(), "b"), 0, context, key, Ct)).IsSuccess.ShouldBeFalse();
        (await postgres.Scalar($"SELECT count(*) FROM {store.Schema}.streams")).ShouldBe(1L);
        (await store.Jobs.Advance(first, Start.AddDays(1), Ct)).ShouldBeFalse();
        (await store.Jobs.Advance(second, Start.AddDays(1), Ct)).ShouldBeTrue();
    }

    [Fact]
    public async Task Concurrent_syncs_of_starting_hosts_add_each_row_once()
    {
        var store = await postgres.IsolatedStore(TimeProvider.System);
        JobSchedule[] declared = [.. Enumerable.Range(0, 50).Select(i => new JobSchedule("Job" + i, Option.None, "s", true, Start))];

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => store.Jobs.Sync(declared, Ct), Ct)));

        results.Sum(r => r.Count(c => c.Kind == JobSyncKind.Added)).ShouldBe(50);    // one host added them, the others saw them
        (await store.Jobs.Rows(Ct)).Count.ShouldBe(50);
    }
}

/// <summary>
/// Chaos (jobs.md §11, 14B): two worker processes claim 3 jobs that fire every second; the test kills a random worker with
/// -9 every 0.5–1.5 s, and each worker crashes right after every 7th commit, before its cursor moves. Bounded by
/// occurrences, never by a wall-clock count: it runs until every job's cursor passed 25 occurrences.
/// Then every occurrence before the cursor committed exactly once, and nothing after it (but the one a kill interrupted).
/// </summary>
[Trait("Category", "Integration")]
public sealed class NpgsqlJobRowsChaosTests(Postgres postgres)
{
    private const int Jobs = 3;
    private const int Occurrences = 25;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Kills_and_crashes_cost_no_gap_and_no_second_commit()
    {
        var store = await postgres.IsolatedStore(TimeProvider.System);
        var first = DateTimeOffset.FromUnixTimeSeconds(TimeProvider.System.GetUtcNow().ToUnixTimeSeconds() + 1);
        _ = await store.Jobs.Sync([.. Enumerable.Range(0, Jobs).Select(i => new JobSchedule("Chaos" + i, Option.None, "every second", true, first))], Ct);
        var workers = new Process?[2];
        var random = new Random(14);
        var kills = 0;
        var restarts = 0;
        var deadline = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                for (var i = 0; i < workers.Length; i++)
                    if (workers[i] is not { HasExited: false })
                    {
                        workers[i]?.Dispose();
                        workers[i] = StartWorker(store.Schema);
                        restarts++;
                    }
                var cursors = await store.Jobs.Rows(Ct);
                if (cursors.All(r => r.NextAt >= first.AddSeconds(Occurrences)))
                    break;
                deadline.Elapsed.ShouldBeLessThan(TimeSpan.FromMinutes(3), $"stuck at {string.Join(", ", cursors.Select(c => c.NextAt))}");
                await Task.Delay(TimeSpan.FromMilliseconds(500 + random.Next(1000)), Ct);
                var victim = workers[random.Next(workers.Length)];
                if (victim is { HasExited: false })
                {
                    victim.Kill();                                                    // SIGKILL
                    kills++;
                }
            }
        }
        finally
        {
            foreach (var worker in workers)
            {
                if (worker is { HasExited: false })
                    worker.Kill();
                worker?.WaitForExit();
                worker?.Dispose();
            }
        }

        var rows = await store.Jobs.Rows(Ct);
        for (var job = 0; job < Jobs; job++)
        {
            var name = "Chaos" + job;
            var cursor = rows.Single(r => r.Name == name).NextAt;
            var committed = await Committed(store.Schema, name);
            var expected = Enumerable.Range(0, (int)(cursor - first).TotalSeconds).Select(s => Text(first.AddSeconds(s))).ToList();
            committed.Where(k => string.CompareOrdinal(k, Text(cursor)) < 0).ShouldBe(expected, $"{name}: a gap or an extra commit before the cursor");
            committed.Count(k => string.CompareOrdinal(k, Text(cursor)) >= 0).ShouldBeLessThanOrEqualTo(1);   // committed, killed before its Move
        }
        (await postgres.Scalar($"SELECT count(*) FROM {store.Schema}.streams")).ShouldBe(
            await postgres.Scalar($"SELECT count(*) FROM {store.Schema}.idempotency_keys"));                  // one commit per key
        TestContext.Current.TestOutputHelper?.WriteLine($"chaos: {kills} kills, {restarts - 2 - kills} crashes after a commit, {Jobs * Occurrences} occurrences checked, {deadline.Elapsed.TotalSeconds:F0} s");
        kills.ShouldBeGreaterThan(0);
        restarts.ShouldBeGreaterThan(kills + 2);                                       // the workers crashed after commits too
    }

    private static string Text(DateTimeOffset at) => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private async Task<List<string>> Committed(string schema, string name)
    {
        await using var command = postgres.DataSource.CreateCommand($"SELECT key FROM {schema}.idempotency_keys WHERE scope = $1 ORDER BY key");
        command.Parameters.Add(new global::Npgsql.NpgsqlParameter { Value = "job:" + name });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var keys = new List<string>();
        while (await reader.ReadAsync(Ct))
            keys.Add(reader.GetString(0));
        return keys;
    }

    private Process StartWorker(string schema)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;          // artifacts/bin/<project>/<configuration>/
        var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "Tarol.Persistence.Npgsql.ChaosWorker", configuration,
            "Tarol.Persistence.Npgsql.ChaosWorker.dll"));
        File.Exists(dll).ShouldBeTrue(dll);
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in new[] { dll, postgres.ConnectionString, schema, "7" })
            start.ArgumentList.Add(argument);
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        var process = Process.Start(start)!;
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginErrorReadLine();
        process.StandardOutput.ReadLine().ShouldBe("ready");
        return process;
    }
}
