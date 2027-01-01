using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence.Contract;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Npgsql.IntegrationTests;

/// <summary>What a package writes in an append's transaction commits with the events or not at all.</summary>
[Trait("Category", "Integration")]
public sealed class CommitPartTests(Postgres postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Notes each commit in a table, and refuses the members called "no@x" after that.</summary>
    private sealed class Notes(string schema) : INpgsqlCommitPart
    {
        public async ValueTask<Violation?> Join(StoreCommit commit, NpgsqlTransaction transaction, CancellationToken cancellationToken)
        {
            await using var note = new NpgsqlCommand($"INSERT INTO {schema}.notes VALUES ($1, $2)", transaction.Connection, transaction);
            note.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = commit.Stream.Id });
            note.Parameters.Add(new NpgsqlParameter<int> { TypedValue = commit.Events.Count });
            await note.ExecuteNonQueryAsync(cancellationToken);
            return commit.Aggregate == typeof(Member) && commit.Events[0].Event is Member.Joined { Email: "no@x" } ? Error.Conflict("Notes.Refused") : null;
        }
    }

    [Fact]
    public async Task A_registered_part_Should_write_with_the_events_and_its_refusal_roll_everything_back()
    {
        var schema = postgres.NewSchema();
        var services = new ServiceCollection();
        services.AddSingleton<INpgsqlCommitPart>(new Notes(schema));
        var codec = Postgres.Codec();
        new TarolBuilder(services, codec.Options, codec).UseNpgsqlStore(_ => postgres.DataSource, new NpgsqlStoreOptions { Schema = schema });
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<NpgsqlAggregateStore>();
        await store.EnsureSchema(Ct);
        await postgres.Execute($"CREATE TABLE {schema}.notes (stream uuid, events int)");
        var context = OperationContext.Start(Actor.User("ada"), Id<ITenant>.New(), TimeProvider.System);

        var member = Member.Join(Id<Member>.New(), "yes@x");
        member.Earn(5).IsSuccess.ShouldBeTrue();
        (await store.Append(member, 0, context, Option.None, Ct)).IsSuccess.ShouldBeTrue();
        (await postgres.Scalar($"SELECT events FROM {schema}.notes WHERE stream = '{member.Id.Value}'")).ShouldBe(2);

        var key = new IdempotencyKey(context.Tenant, "s", "k");
        (await store.Append(Member.Join(Id<Member>.New(), "no@x"), 0, context, key, Ct)).TryGetValue(out Violation? refused).ShouldBeTrue();
        refused.ShouldBeOfType<Error>().Code.ShouldBe("Notes.Refused");
        (await store.Append(member, 0, context, Option.None, Ct)).IsSuccess.ShouldBeFalse();        // a version conflict: the part isn't asked
        (await postgres.Scalar($"SELECT count(*) FROM {schema}.notes")).ShouldBe(1L);
        (await postgres.Scalar($"SELECT count(*) FROM {schema}.streams")).ShouldBe(1L);
        (await store.Seen(key, Ct)).IsNone.ShouldBeTrue();
    }
}
