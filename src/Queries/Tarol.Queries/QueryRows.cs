using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Persistence;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Queries;

/// <summary>How long a reading reaction waits for a projection (N-8; register one in the services to change it).</summary>
public sealed class QueryRowsOptions
{
    /// <summary>
    /// How long <see cref="QueryRows.Rows{TRow}(Func{ListQuery, ListQuery}?, CancellationToken)"/> waits until the projection has
    /// handled the reaction's event (default 30 s); then it throws <see cref="TimeoutException"/> and the worker retries the row.
    /// </summary>
    public TimeSpan Wait { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// The rows of a query for a <b>reading reaction</b> (N-8): an <c>[OnEvent&lt;T&gt;]</c> factory that takes it last returns
/// <c>IAsyncEnumerable</c> of its change, one per row (e.g. a policy added to an asset type, applied to each asset of the type).
/// The rows are the event's tenant's, read after the projection has handled the event (<see cref="IProjectionPositions"/>), so
/// every row a commit before the event wrote is there; they are read page by page in the id order.
/// </summary>
/// <example>
/// <code>
/// public sealed partial record ApplyPolicy(Id&lt;Asset&gt; Asset, string Policy) : IChange&lt;Asset&gt;
/// {
///     [OnEvent&lt;AssetType.PolicyAdded&gt;]
///     public static IAsyncEnumerable&lt;ApplyPolicy&gt; From(AssetType.PolicyAdded e, RecordedEvent recorded, QueryRows rows)
///         => rows.Rows&lt;AssetRow&gt;(q =&gt; q with { Filters = [new("type", recorded.StreamId)] })
///                .Select(asset =&gt; new ApplyPolicy(new Id&lt;Asset&gt;(asset.Id), e.Policy));
///     public Result Execute(Asset asset, ChangeContext context) =&gt; asset.Apply(Policy);
/// }
/// </code>
/// </example>
/// <remarks>
/// Each element runs with its own key (the reaction, the event and the element's target), so a retried row commits each target once.
/// Needs the read stores in the process that runs the reactions (<c>UseInMemoryReadModels</c> or <c>UseNpgsqlReadModels</c>,
/// which register <see cref="IReadModels"/> and <see cref="IProjectionPositions"/>).
/// </remarks>
public sealed class QueryRows : IReactionReader<QueryRows>
{
    private readonly IReadModels _readModels;
    private readonly IProjectionPositions _positions;
    private readonly TimeSpan _wait;

    /// <summary>Creates the rows of one reaction's event.</summary>
    /// <param name="readModels">The read stores.</param>
    /// <param name="positions">Where the projections stand.</param>
    /// <param name="tenant">The event's tenant.</param>
    /// <param name="position">The event's feed position (<see cref="GlobalPosition.Start"/>: read without waiting).</param>
    /// <param name="wait">How long to wait for a projection.</param>
    public QueryRows(IReadModels readModels, IProjectionPositions positions, Option<Id<ITenant>> tenant, GlobalPosition position, TimeSpan wait)
    {
        ArgumentNullException.ThrowIfNull(readModels);
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero);
        _readModels = readModels;
        _positions = positions;
        _wait = wait;
        Tenant = tenant;
        Position = position;
    }

    /// <summary>The tenant whose rows are read: the event's.</summary>
    public Option<Id<ITenant>> Tenant { get; }

    /// <summary>The position the projection must have handled before its rows are read: the event's.</summary>
    public GlobalPosition Position { get; }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The services have no <see cref="IReadModels"/> or <see cref="IProjectionPositions"/>.</exception>
    public static QueryRows Create(IServiceProvider services, PositionedEvent positioned)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(positioned);
        return new QueryRows(services.GetRequiredService<IReadModels>(), services.GetRequiredService<IProjectionPositions>(),
            positioned.Event.Context.Tenant, positioned.Position, (services.GetService<QueryRowsOptions>() ?? new QueryRowsOptions()).Wait);
    }

    /// <summary>
    /// Every row of <typeparamref name="TRow"/> in the event's tenant that <paramref name="where"/>'s filters select, in the id
    /// order, read in pages of <see cref="ListQuery.MaxLimit"/> after the projection has handled the event. The tenant, cursor,
    /// offset, limit and sort of the query are the reader's.
    /// </summary>
    /// <typeparam name="TRow">The projection's row.</typeparam>
    /// <param name="where">Adds the filters (<see cref="ListQuery.Filters"/>, <see cref="ListQuery.Sets"/>, <see cref="ListQuery.Ranges"/>); <see langword="null"/> for every row.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>The rows.</returns>
    /// <exception cref="TimeoutException">The projection did not reach the event within <see cref="QueryRowsOptions.Wait"/> (the row is retried).</exception>
    /// <exception cref="InvalidOperationException">The store refused the query.</exception>
    /// <exception cref="ArgumentException">A filter names no column of the projection.</exception>
    public async IAsyncEnumerable<TRow> Rows<TRow>(Func<ListQuery, ListQuery>? where = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        where TRow : class, IProjection<TRow>
    {
        if (Position > GlobalPosition.Start && !await _positions.WaitFor<TRow>(Position, _wait, cancellationToken).ConfigureAwait(false))
            throw new TimeoutException($"The projection {TRow.Name} did not reach the event's position within {_wait}; the reaction is tried again.");
        var tenant = Tenant.TryGetValue(out Id<ITenant> id) ? id.Value : Guid.Empty;
        var query = new ListQuery(tenant);
        if (where is not null)
            query = where(query);
        query = query with { Tenant = tenant, After = null, Offset = null, Limit = ListQuery.MaxLimit, Sort = null, Descending = false, Count = false };
        var store = _readModels.Store<TRow>();
        while (true)
        {
            var result = await store.Search(query, cancellationToken).ConfigureAwait(false);
            if (!result.TryGetValue(out Page<TRow>? page))
                throw new InvalidOperationException($"The rows of {TRow.Name} could not be read: {(result.TryGetValue(out Violation? violation) ? violation : "no page")}.");
            foreach (var row in page.Items)
                yield return row;
            if (page.Next is null)
                yield break;
            query = query with { After = page.Next };
        }
    }

    /// <summary>The rows of <typeparamref name="TRow"/> whose columns equal <paramref name="filters"/> (see <see cref="Rows{TRow}(Func{ListQuery, ListQuery}?, CancellationToken)"/>).</summary>
    /// <typeparam name="TRow">The projection's row.</typeparam>
    /// <param name="filters">The equality filters, all must hold.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>The rows.</returns>
    public IAsyncEnumerable<TRow> Rows<TRow>(IReadOnlyList<ColumnFilter> filters, CancellationToken cancellationToken = default)
        where TRow : class, IProjection<TRow>
    {
        ArgumentNullException.ThrowIfNull(filters);
        return Rows<TRow>(q => q with { Filters = [.. q.Filters, .. filters] }, cancellationToken);
    }
}
