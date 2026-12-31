namespace Tarol.Queries;

/// <summary>
/// Declares a row record as a projection (docs/architecture/queries.md §3, QR-2): a static <c>When(event)</c> creates the
/// row of a stream from its first relevant event, instance <c>When(event)</c> methods return the next row. The generator
/// implements <see cref="IProjection{TRow}"/> on the record: the switch over the events and the column map.
/// </summary>
/// <example>
/// <code>
/// [Projection("auction-list", Version = 1)]
/// public sealed partial record AuctionRow(Guid Id, string Title, [Sort] DateTimeOffset EndsAt, AuctionStatus Status)
/// {
///     public static AuctionRow When(Auction.Opened e, RecordedEvent r) => new(r.StreamId, e.Title, e.EndsAt, AuctionStatus.Open);
///     public AuctionRow When(Auction.Closed e) => this with { Status = AuctionStatus.Closed };
/// }
/// </code>
/// </example>
/// <param name="name">The projection's name: lowercase letters, digits and hyphens, at most 40 characters, starting with a letter.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ProjectionAttribute(string name) : Attribute
{
    /// <summary>The projection's name; with <see cref="Version"/> it names the read table (<c>rm_&lt;name&gt;_v&lt;version&gt;</c>).</summary>
    public string Name { get; } = name;

    /// <summary>
    /// The version of the row's shape and logic (default 1). Raising it is the rebuild (QR-3): the new version is built from
    /// the start of the feed next to the old one, which keeps serving the code that reads it.
    /// </summary>
    public int Version { get; set; } = 1;

    /// <summary>
    /// One row per entity instead of per stream (TN-54, owner decision P-1): the row key is the event's entity id, events of the
    /// aggregate root are not applied, and the row keeps its stream for erasure and retention (an indexed <c>stream_id</c> column
    /// in PostgreSQL). The <c>When</c> methods take the entity's events, e.g. <c>static AllergyRow When(Allergy.Noted e, RecordedEvent r)</c>.
    /// </summary>
    public bool PerEntity { get; set; }

    /// <summary>
    /// The rows are written by an <see cref="ISqlProjection{TRow}"/> (TN-54, owner decision P-2): a read model computed in SQL (a
    /// join over two aggregate types, a monthly sum) that list and row queries (<see cref="IQuery{TRow}"/>,
    /// <see cref="IRowQuery{TRow}"/>) read like any other. The record declares the columns only: no <c>When</c> methods (TQRY002),
    /// not <see cref="PerEntity"/>, and no row host (<c>Add&lt;TRow&gt;()</c> refuses it; register the SQL projection instead).
    /// </summary>
    public bool Sql { get; set; }

    /// <summary>
    /// The aggregate whose <c>Read&lt;T&gt;</c> grant the list and row endpoints of an SQL projection's rows need (<see cref="Sql"/>;
    /// a row projection's is the aggregate of its events): <c>[Projection("billing", Sql = true, Aggregate = typeof(Facility))]</c>.
    /// Without it the rows have no endpoint (TWEB001).
    /// </summary>
    public Type? Aggregate { get; set; }
}

/// <summary>
/// Marks a row member as a sort of list queries (QR-4): the read table gets an index (tenant, column, id), and query
/// records may name it in their sort enum. Sort members are non-nullable scalars (TQRY004).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, Inherited = false)]
public sealed class SortAttribute : Attribute;

/// <summary>
/// Makes a row member a <b>copy</b> of a member of another projection's row (Tarol Atlas 03): the row's
/// <paramref name="reference"/> column holds the id of a <typeparamref name="TFrom"/> row (in the same tenant), and the member
/// holds that row's <paramref name="member"/>, kept in step by the projection host (a rename re-copies into every row that
/// references it). Without a referenced row the member holds its type's empty value (<c>""</c> for a non-nullable
/// <see cref="string"/>, <see langword="null"/> for a nullable member, <c>default</c> otherwise). The copy is a column: it filters
/// and sorts like any other. The generator writes the code (TQRY007 checks the declaration).
/// </summary>
/// <example>
/// <code>
/// [Projection("components", Version = 2)]
/// public sealed partial record ComponentRow(Guid Id, [Sort] string Name, Guid System)
/// {
///     [From&lt;SystemRow&gt;(nameof(System), nameof(SystemRow.Name))]
///     [Sort] public string SystemName { get; init; } = "";
/// }
/// </code>
/// </example>
/// <typeparam name="TFrom">The referenced projection's row record (a row projection per stream, not this one).</typeparam>
/// <param name="reference">The row member holding the referenced row's id (<c>nameof(System)</c>): a <see cref="Guid"/> or <c>Guid?</c> column.</param>
/// <param name="member">The referenced row's member to copy (<c>nameof(SystemRow.Name)</c>): a column of the same type as this member.</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, Inherited = false)]
public sealed class FromAttribute<TFrom>(string reference, string member) : Attribute
    where TFrom : class
{
    /// <summary>The row member holding the referenced row's id.</summary>
    public string Reference { get; } = reference;

    /// <summary>The referenced row's member that is copied.</summary>
    public string Member { get; } = member;
}

/// <summary>
/// Makes a row member a <b>rollup</b> (Tarol Atlas 07): the number of rows of the <b>referencing</b> projection
/// <typeparamref name="TFrom"/> whose <paramref name="reference"/> column holds this row's id (in the same tenant), the reverse
/// of <see cref="FromAttribute{TFrom}"/>. The reference is a <see cref="Guid"/>, <c>Guid?</c> or a list of ids
/// (<c>Guid[]</c>, <c>IReadOnlyList&lt;Guid&gt;</c>; a row that lists the id twice counts once). The stores keep the value in
/// step in the batch that changes a referencing row (docs/migration/queries.md §23). The member is an <see cref="int"/> column:
/// it filters, ranges and sorts like any other. The generator writes the code (TQRY008 checks the declaration).
/// </summary>
/// <example>
/// <code>
/// [Projection("systems", Version = 3)]
/// public sealed partial record SystemRow(Guid Id, [Sort] string Name)
/// {
///     [Count&lt;ComponentRow&gt;(nameof(ComponentRow.System), Where = nameof(ComponentRow.IsActive))]
///     [Sort] public int Components { get; init; }
/// }
/// </code>
/// </example>
/// <typeparam name="TFrom">The referencing projection's row record (a row projection, not this one, not an SQL projection).</typeparam>
/// <param name="reference">The member of <typeparamref name="TFrom"/> holding the id of this row (<c>nameof(ComponentRow.System)</c>).</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, Inherited = false)]
public sealed class CountAttribute<TFrom>(string reference) : Attribute
    where TFrom : class
{
    /// <summary>The member of the referencing row holding this row's id.</summary>
    public string Reference { get; } = reference;

    /// <summary>
    /// A non-nullable <see cref="bool"/> column of the referencing row (<c>nameof(ComponentRow.IsActive)</c>): only the rows where
    /// it is <see langword="true"/> count. <see langword="null"/> (the default): every referencing row counts.
    /// </summary>
    public string? Where { get; set; }

    /// <summary>
    /// A <see cref="System.Guid"/> or <see cref="System.Guid"/>? column of <b>this</b> row that the reference is matched to instead of
    /// this row's id (<c>nameof(SpaceRow.Type)</c>, queries.md §29): a referencing row counts for every row whose column holds the id
    /// its reference holds. <see langword="null"/> (the default): the reference holds this row's id.
    /// </summary>
    public string? On { get; set; }

    /// <summary>
    /// A second reference of the referencing row (a <see cref="System.Guid"/>, <see cref="System.Guid"/>? or a list of them,
    /// <c>nameof(SpaceTypeNeedRow.Sites)</c>, §29), matched to <see cref="AndOn"/>: a referencing row counts for a row only where both
    /// match. Set both or neither.
    /// </summary>
    public string? AndReference { get; set; }

    /// <summary>With <see cref="AndReference"/>: the <see cref="System.Guid"/> or <see cref="System.Guid"/>? column of <b>this</b> row it is matched to (<c>nameof(SpaceRow.Site)</c>).</summary>
    public string? AndOn { get; set; }
}

/// <summary>
/// Makes a row member a <b>rollup</b> (Tarol Atlas 07): the distinct values of <paramref name="member"/> of the rows of the
/// referencing projection <typeparamref name="TFrom"/> whose <paramref name="reference"/> column holds this row's id, sorted as
/// PostgreSQL orders them (ids by their bytes, text ordinally, numbers by value). <paramref name="member"/> is a scalar column
/// (a <see langword="null"/> value is left out), an array column (its elements are collected), or <c>Id</c> (the referencing rows'
/// ids). The member is an array column (<c>IReadOnlyList&lt;Guid&gt;</c>, <c>string[]</c>, …): set filters work on it like on any
/// list column. Kept in step like <see cref="CountAttribute{TFrom}"/> (TQRY008 checks the declaration).
/// </summary>
/// <example>
/// <code>
/// [Collect&lt;LinkRow&gt;(nameof(LinkRow.Target), nameof(LinkRow.Source), Where = nameof(LinkRow.IsActive))]
/// public IReadOnlyList&lt;Guid&gt; NeededBy { get; init; } = [];
/// </code>
/// </example>
/// <typeparam name="TFrom">The referencing projection's row record.</typeparam>
/// <param name="reference">The member of <typeparamref name="TFrom"/> holding the id of this row.</param>
/// <param name="member">The member of <typeparamref name="TFrom"/> whose values are collected (<c>nameof(LinkRow.Source)</c>, or <c>nameof(LinkRow.Id)</c>).</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, Inherited = false)]
public sealed class CollectAttribute<TFrom>(string reference, string member) : Attribute
    where TFrom : class
{
    /// <summary>The member of the referencing row holding this row's id.</summary>
    public string Reference { get; } = reference;

    /// <summary>The member of the referencing row whose values are collected.</summary>
    public string Member { get; } = member;

    /// <summary>A non-nullable <see cref="bool"/> column of the referencing row: only the rows where it is <see langword="true"/> are collected.</summary>
    public string? Where { get; set; }

    /// <summary>
    /// A <see cref="System.Guid"/> or <see cref="System.Guid"/>? column of <b>this</b> row that the reference is matched to instead of
    /// this row's id (<c>nameof(SpaceRow.Type)</c>, queries.md §29): a referencing row counts for every row whose column holds the id
    /// its reference holds. <see langword="null"/> (the default): the reference holds this row's id.
    /// </summary>
    public string? On { get; set; }

    /// <summary>
    /// A second reference of the referencing row (a <see cref="System.Guid"/>, <see cref="System.Guid"/>? or a list of them,
    /// <c>nameof(SpaceTypeNeedRow.Sites)</c>, §29), matched to <see cref="AndOn"/>: a referencing row counts for a row only where both
    /// match. Set both or neither.
    /// </summary>
    public string? AndReference { get; set; }

    /// <summary>With <see cref="AndReference"/>: the <see cref="System.Guid"/> or <see cref="System.Guid"/>? column of <b>this</b> row it is matched to (<c>nameof(SpaceRow.Site)</c>).</summary>
    public string? AndOn { get; set; }
}

/// <summary>
/// Makes a row member a <b>rollup</b> (Tarol Atlas D-21): the highest value of <paramref name="member"/> among the rows of the
/// referencing projection <typeparamref name="TFrom"/> whose <paramref name="reference"/> column holds this row's id (in the same
/// tenant), or <see langword="null"/> when no such row has a value. <paramref name="member"/> is a scalar column of an orderable type:
/// an enum (ordered by its declaration order, which the generator requires to be the order of its values), <see cref="short"/>,
/// <see cref="int"/>, <see cref="long"/>, <see cref="decimal"/>, <see cref="DateOnly"/>, <see cref="DateTimeOffset"/> or
/// <see cref="string"/> (ordinal); <see langword="null"/> values are skipped. The member is the nullable form of that type
/// (<c>ProtectionLevel?</c>): never a default value for "none". Kept in step like <see cref="CountAttribute{TFrom}"/>, including when
/// <paramref name="member"/> or <see cref="Where"/> is a <see cref="FromAttribute{TFrom}"/> copy that changes upstream (TQRY008 checks the
/// declaration).
/// </summary>
/// <example>
/// <code>
/// [Max&lt;NeedRow&gt;(nameof(NeedRow.Space), nameof(NeedRow.ProcessProtection), Where = nameof(NeedRow.IsActive))]
/// public ProtectionLevel? Protection { get; init; }
/// </code>
/// </example>
/// <typeparam name="TFrom">The referencing projection's row record.</typeparam>
/// <param name="reference">The member of <typeparamref name="TFrom"/> holding the id of this row.</param>
/// <param name="member">The member of <typeparamref name="TFrom"/> whose highest value is kept.</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, Inherited = false)]
public sealed class MaxAttribute<TFrom>(string reference, string member) : Attribute
    where TFrom : class
{
    /// <summary>The member of the referencing row holding this row's id.</summary>
    public string Reference { get; } = reference;

    /// <summary>The member of the referencing row whose highest value is kept.</summary>
    public string Member { get; } = member;

    /// <summary>A non-nullable <see cref="bool"/> column of the referencing row: only the rows where it is <see langword="true"/> take part.</summary>
    public string? Where { get; set; }

    /// <summary>
    /// A <see cref="System.Guid"/> or <see cref="System.Guid"/>? column of <b>this</b> row that the reference is matched to instead of
    /// this row's id (<c>nameof(SpaceRow.Type)</c>, queries.md §29): a referencing row counts for every row whose column holds the id
    /// its reference holds. <see langword="null"/> (the default): the reference holds this row's id.
    /// </summary>
    public string? On { get; set; }

    /// <summary>
    /// A second reference of the referencing row (a <see cref="System.Guid"/>, <see cref="System.Guid"/>? or a list of them,
    /// <c>nameof(SpaceTypeNeedRow.Sites)</c>, §29), matched to <see cref="AndOn"/>: a referencing row counts for a row only where both
    /// match. Set both or neither.
    /// </summary>
    public string? AndReference { get; set; }

    /// <summary>With <see cref="AndReference"/>: the <see cref="System.Guid"/> or <see cref="System.Guid"/>? column of <b>this</b> row it is matched to (<c>nameof(SpaceRow.Site)</c>).</summary>
    public string? AndOn { get; set; }

    /// <summary>
    /// A <see cref="System.Guid"/> or <see cref="System.Guid"/>? column of <b>this</b> row naming the row it lies inside
    /// (<c>nameof(SpaceRow.Parent)</c>, queries.md §27): the highest value is then taken over the referencing rows of this row <b>and of every row
    /// below it</b> through that column, to any depth. A loop in the hierarchy ends at the first row seen again. <see langword="null"/>
    /// (the default): this row's referencing rows only.
    /// </summary>
    public string? Within { get; set; }

    /// <summary>
    /// With <see cref="Within"/>: a non-nullable <see cref="bool"/> column of <b>this</b> row (<c>nameof(SpaceRow.IsActive)</c>); a row
    /// below is entered (with the rows below it) only where it is <see langword="true"/>. The row itself always counts.
    /// </summary>
    public string? WithinWhere { get; set; }
}

/// <summary>
/// Makes a row member a <b>rollup</b>: the lowest value of <paramref name="member"/> among the referencing rows, or
/// <see langword="null"/> when none has a value. The same rules as <see cref="MaxAttribute{TFrom}"/>.
/// </summary>
/// <example>
/// <code>
/// [Min&lt;NeedRow&gt;(nameof(NeedRow.Space), nameof(NeedRow.ReviewDue), Where = nameof(NeedRow.IsActive))]
/// public DateOnly? NextReview { get; init; }
/// </code>
/// </example>
/// <typeparam name="TFrom">The referencing projection's row record.</typeparam>
/// <param name="reference">The member of <typeparamref name="TFrom"/> holding the id of this row.</param>
/// <param name="member">The member of <typeparamref name="TFrom"/> whose lowest value is kept.</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, Inherited = false)]
public sealed class MinAttribute<TFrom>(string reference, string member) : Attribute
    where TFrom : class
{
    /// <summary>The member of the referencing row holding this row's id.</summary>
    public string Reference { get; } = reference;

    /// <summary>The member of the referencing row whose lowest value is kept.</summary>
    public string Member { get; } = member;

    /// <summary>A non-nullable <see cref="bool"/> column of the referencing row: only the rows where it is <see langword="true"/> take part.</summary>
    public string? Where { get; set; }

    /// <summary>
    /// A <see cref="System.Guid"/> or <see cref="System.Guid"/>? column of <b>this</b> row that the reference is matched to instead of
    /// this row's id (<c>nameof(SpaceRow.Type)</c>, queries.md §29): a referencing row counts for every row whose column holds the id
    /// its reference holds. <see langword="null"/> (the default): the reference holds this row's id.
    /// </summary>
    public string? On { get; set; }

    /// <summary>
    /// A second reference of the referencing row (a <see cref="System.Guid"/>, <see cref="System.Guid"/>? or a list of them,
    /// <c>nameof(SpaceTypeNeedRow.Sites)</c>, §29), matched to <see cref="AndOn"/>: a referencing row counts for a row only where both
    /// match. Set both or neither.
    /// </summary>
    public string? AndReference { get; set; }

    /// <summary>With <see cref="AndReference"/>: the <see cref="System.Guid"/> or <see cref="System.Guid"/>? column of <b>this</b> row it is matched to (<c>nameof(SpaceRow.Site)</c>).</summary>
    public string? AndOn { get; set; }

    /// <summary>
    /// A <see cref="System.Guid"/> or <see cref="System.Guid"/>? column of <b>this</b> row naming the row it lies inside
    /// (<c>nameof(SpaceRow.Parent)</c>, queries.md §27): the lowest value is then taken over the referencing rows of this row <b>and of every row
    /// below it</b> through that column, to any depth. A loop in the hierarchy ends at the first row seen again. <see langword="null"/>
    /// (the default): this row's referencing rows only.
    /// </summary>
    public string? Within { get; set; }

    /// <summary>
    /// With <see cref="Within"/>: a non-nullable <see cref="bool"/> column of <b>this</b> row (<c>nameof(SpaceRow.IsActive)</c>); a row
    /// below is entered (with the rows below it) only where it is <see langword="true"/>. The row itself always counts.
    /// </summary>
    public string? WithinWhere { get; set; }
}

/// <summary>
/// Makes a member of a list query record a lower bound (TN-44): the endpoint lists the rows whose
/// <paramref name="member"/> is at least the value (<c>&gt;=</c>; a <see langword="null"/> column never matches). The member
/// is nullable, its type is the column's, and absent means no bound: <c>[AtLeast(nameof(AttendanceRow.Day))] DateOnly? From</c>.
/// </summary>
/// <param name="member">The row member (<c>nameof(Row.Day)</c>).</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, Inherited = false)]
public sealed class AtLeastAttribute(string member) : Attribute
{
    /// <summary>The row member the bound applies to.</summary>
    public string Member { get; } = member;
}

/// <summary>
/// Makes a member of a list query record an upper bound (TN-44): the rows whose <paramref name="member"/> is at most the value
/// (<c>&lt;=</c>, inclusive). With an <see cref="AtLeastAttribute"/> member on the same row member it is a closed range.
/// </summary>
/// <param name="member">The row member (<c>nameof(Row.Day)</c>).</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, Inherited = false)]
public sealed class AtMostAttribute(string member) : Attribute
{
    /// <summary>The row member the bound applies to.</summary>
    public string Member { get; } = member;
}

/// <summary>
/// Makes a member of a list query record a search by part of a text: the endpoint lists the rows where one of
/// <paramref name="members"/> contains the value, in upper or lower case (<c>É</c> is <c>é</c>, but not <c>e</c>; <c>%</c> and <c>_</c> are
/// ordinary characters). The members are texts of the row, the member itself is a nullable <see cref="string"/>; absent or empty means
/// no search, and more than <see cref="TextFilter.MaxLength"/> characters are 400:
/// <c>[Contains(nameof(ComponentRow.Name), nameof(ComponentRow.Key))] string? Q</c>. The database reads the tenant's rows one by one: for
/// ranked results, or for much text, use <c>Tarol.Search</c>.
/// </summary>
/// <param name="members">The row members (<c>nameof(Row.Name)</c>), at least one.</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, Inherited = false)]
public sealed class ContainsAttribute(params string[] members) : Attribute
{
    /// <summary>The row members searched; one of them must contain the value.</summary>
    public IReadOnlyList<string> Members { get; } = members;
}

/// <summary>Marks a member of a query record's sort enum as descending (the row id, the tie-break, descends with it).</summary>
[AttributeUsage(AttributeTargets.Field, Inherited = false)]
public sealed class DescendingAttribute : Attribute;

/// <summary>
/// The marker of a list query record over the projection <typeparamref name="TRow"/>: <c>Tarol.Changes.AspNetCore</c>
/// generates a GET endpoint for it (<c>[Endpoint("GET /auctions")]</c>, step 12C).
/// </summary>
/// <typeparam name="TRow">The projection's row record.</typeparam>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1040:Avoid empty interfaces", Justification = "A marker the endpoint generator reads; it names the projection a query record lists (queries.md §5).")]
public interface IQuery<TRow>
    where TRow : class, IProjection<TRow>;

/// <summary>
/// The marker of a query for <b>one</b> row of the projection <typeparamref name="TRow"/> (TN-54, Tatalu FB-F01.2-4: one row
/// per tenant, a history row): <c>Tarol.Changes.AspNetCore</c> generates a GET endpoint answering the row as JSON (404 when
/// the stream has none). The row is the one of the route member (a <see cref="Guid"/> or an <c>Id&lt;T&gt;</c>), or, with no
/// member, the caller's tenant's row of a <c>[PerTenant]</c> aggregate. The grant, <c>Tarol-Read-After</c> and 503 while building
/// are a list's; the found row is then judged by the caller's <c>IListScope</c> (404) and by the row rules of its aggregate (403),
/// which is loaded for it (for a <see cref="ProjectionAttribute.PerEntity"/> row, the entity's). A row of an SQL projection has no
/// aggregate: only the scope judges it.
/// </summary>
/// <example><code>[Endpoint("GET /caregiver/changes")] public sealed record CaregiverChanges : IRowQuery&lt;CaregiverChangesRow&gt;;</code></example>
/// <typeparam name="TRow">The projection's row record.</typeparam>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1040:Avoid empty interfaces", Justification = "A marker the endpoint generator reads; it names the projection whose row a query reads.")]
public interface IRowQuery<TRow>
    where TRow : class, IProjection<TRow>;
