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
/// The rows of a query for a <b>reading reaction</b> (N-8), and their count for a <b>reading change</b> (N-37,
/// <c>IReads&lt;T, QueryRows, long&gt;</c>: see <see cref="Count{TRow}(IReadOnlyList{ColumnFilter}, CancellationToken)"/>): an <c>[OnEvent&lt;T&gt;]</c> factory that takes it last returns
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
public sealed class QueryRows : IReactionReader<QueryRows>, IChangeReader<QueryRows>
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
    /// The reader of one run of a reading change (N-37): the operation's tenant, read without waiting (a change has no event
    /// position to wait for), so the rows lag the commits by the projection's lag.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="operation">The change's operation.</param>
    /// <returns>The reader.</returns>
    /// <exception cref="InvalidOperationException">The services have no <see cref="IReadModels"/> or <see cref="IProjectionPositions"/>.</exception>
    public static QueryRows Create(IServiceProvider services, OperationContext operation)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(operation);
        return new QueryRows(services.GetRequiredService<IReadModels>(), services.GetRequiredService<IProjectionPositions>(),
            operation.Tenant, GlobalPosition.Start, (services.GetService<QueryRowsOptions>() ?? new QueryRowsOptions()).Wait);
    }

    /// <summary>
    /// How many rows of <typeparamref name="TRow"/> in the reader's tenant <paramref name="where"/>'s filters select (N-37): "the
    /// active components of this system". After waiting for the reader's position as <see cref="Rows{TRow}(Func{ListQuery, ListQuery}?, CancellationToken)"/>
    /// does, it refuses to count while the projection is still building (its rows are incomplete).
    /// </summary>
    /// <typeparam name="TRow">The projection's row.</typeparam>
    /// <param name="where">Adds the filters (<see cref="ListQuery.Filters"/>, <see cref="ListQuery.Sets"/>, <see cref="ListQuery.Ranges"/>, <see cref="ListQuery.Texts"/>); <see langword="null"/> for every row.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The count, or 503 <c>Projection.Building</c> while the projection catches up.</returns>
    /// <exception cref="TimeoutException">The projection did not reach the reader's position within <see cref="QueryRowsOptions.Wait"/>.</exception>
    /// <exception cref="InvalidOperationException">The store refused the query.</exception>
    /// <exception cref="ArgumentException">A filter names no column of the projection.</exception>
    public async ValueTask<Result<long>> Count<TRow>(Func<ListQuery, ListQuery>? where = null, CancellationToken cancellationToken = default)
        where TRow : class, IProjection<TRow>
    {
        if (Position > GlobalPosition.Start && !await _positions.WaitFor<TRow>(Position, _wait, cancellationToken).ConfigureAwait(false))
            throw new TimeoutException($"The projection {TRow.Name} did not reach the position {Position} within {_wait}.");
        if ((await _positions.Checkpoint<TRow>(cancellationToken).ConfigureAwait(false)).State == ProjectionState.Building)
            return Error.Unavailable(BuildingCode, $"The projection '{TRow.Name}' v{TRow.Version} is being built.");
        var tenant = Tenant.TryGetValue(out Id<ITenant> id) ? id.Value : Guid.Empty;
        var query = new ListQuery(tenant);
        if (where is not null)
            query = where(query);
        query = query with { Tenant = tenant, After = null, Offset = null, Limit = 1, Sort = null, Descending = false, Count = true };
        var result = await _readModels.Store<TRow>().Search(query, cancellationToken).ConfigureAwait(false);
        if (!result.TryGetValue(out Page<TRow>? page))
            throw new InvalidOperationException($"The rows of {TRow.Name} could not be counted: {(result.TryGetValue(out Violation? violation) ? violation : "no page")}.");
        return page.Total ?? throw new InvalidOperationException($"The store of {TRow.Name} did not count the rows.");
    }

    /// <summary>The count of the rows of <typeparamref name="TRow"/> whose columns equal <paramref name="filters"/> (see <see cref="Count{TRow}(Func{ListQuery, ListQuery}?, CancellationToken)"/>).</summary>
    /// <typeparam name="TRow">The projection's row.</typeparam>
    /// <param name="filters">The equality filters, all must hold.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The count, or 503 <c>Projection.Building</c>.</returns>
    public ValueTask<Result<long>> Count<TRow>(IReadOnlyList<ColumnFilter> filters, CancellationToken cancellationToken = default)
        where TRow : class, IProjection<TRow>
    {
        ArgumentNullException.ThrowIfNull(filters);
        return Count<TRow>(q => q with { Filters = [.. q.Filters, .. filters] }, cancellationToken);
    }

    /// <summary>The code of <see cref="Count{TRow}(Func{ListQuery, ListQuery}?, CancellationToken)"/>'s refusal while the projection builds (503, as a list answers).</summary>
    public const string BuildingCode = "Projection.Building";

    /// <summary>
    /// Every row of <typeparamref name="TRow"/> in the event's tenant that <paramref name="where"/>'s filters select, in the id
    /// order, read in pages of <see cref="ListQuery.MaxLimit"/> after the projection has handled the event. The tenant, cursor,
    /// offset, limit and sort of the query are the reader's.
    /// </summary>
    /// <typeparam name="TRow">The projection's row.</typeparam>
    /// <param name="where">Adds the filters (<see cref="ListQuery.Filters"/>, <see cref="ListQuery.Sets"/>, <see cref="ListQuery.Ranges"/>, <see cref="ListQuery.Texts"/>); <see langword="null"/> for every row.</param>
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
