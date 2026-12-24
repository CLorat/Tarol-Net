using System.Security.Claims;
using Tarol.Primitives;
using Tarol.Results;

namespace Tarol.Changes;

/// <summary>
/// The resource permission, checked by the pipeline after the load, before the expected version is compared and before
/// <c>Execute</c> (for a creation: on the new aggregate, before the invariants). The pipeline asks only for runs that carry
/// a principal (<see cref="ChangeOptions.Principal"/>); internal runs are not checked. <c>Tarol.Security</c> implements it
/// with ASP.NET Core authorization (docs/architecture/rest.md §3).
/// </summary>
public interface IChangeAuthorization
{
    /// <summary>Whether the caller may apply <paramref name="change"/> to <paramref name="aggregate"/>.</summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <param name="change">The change (its type is the action).</param>
    /// <param name="aggregate">The resource.</param>
    /// <param name="context">The operation, the time and the change's <c>[Read]</c> aggregates.</param>
    /// <param name="principal">The caller's claims (anonymous when the caller is not authenticated).</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>Success, or <c>Error.Unauthorized</c> / <c>Error.Forbidden</c>.</returns>
    ValueTask<Result> Check<T>(object change, T aggregate, ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
        where T : AggregateRoot<T>, IAggregateRoot<T>;

    /// <summary>
    /// Whether the caller may list <typeparamref name="T"/> (a list query over a projection of its events, QR-6): the read
    /// intent without a resource, so only grants by role apply; row rules, which judge one loaded aggregate, do not run on
    /// lists. The default refuses (fail closed); <c>Tarol.Security</c> asks its role map for <c>Read&lt;T&gt;</c>.
    /// </summary>
    /// <typeparam name="T">The aggregate whose projection is listed.</typeparam>
    /// <param name="context">The operation and the time.</param>
    /// <param name="principal">The caller's claims.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>Success, or <c>Error.Unauthorized</c> / <c>Error.Forbidden</c>.</returns>
    ValueTask<Result> CheckList<T>(ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => ValueTask.FromResult<Result>(principal?.Identity?.IsAuthenticated == true ? Error.Forbidden("Auth.Forbidden") : Error.Unauthorized("Auth.Required"));

    /// <summary>
    /// <see cref="Check{T}(object, T, ChangeContext, ClaimsPrincipal, CancellationToken)"/> for one view (TN-43, owner decision
    /// VA-2): a <see cref="ReadScope.Restricted"/> view needs its own grant (<c>MayRead&lt;T, TView&gt;</c>); the row rules of
    /// the read still run. A row query of an aggregate's row asks it too, after <c>CheckList</c>. The default ignores the scope.
    /// </summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <param name="change">The read intent.</param>
    /// <param name="aggregate">The resource.</param>
    /// <param name="context">The operation and the time.</param>
    /// <param name="principal">The caller's claims.</param>
    /// <param name="scope">The view and whether it is restricted.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>Success, or <c>Error.Unauthorized</c> / <c>Error.Forbidden</c>.</returns>
    ValueTask<Result> Check<T>(object change, T aggregate, ChangeContext context, ClaimsPrincipal principal, ReadScope scope, CancellationToken cancellationToken)
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => Check(change, aggregate, context, principal, cancellationToken);

    /// <summary><see cref="CheckList{T}(ChangeContext, ClaimsPrincipal, CancellationToken)"/> for one list or row query (TN-43, VA-2).</summary>
    /// <typeparam name="T">The aggregate whose projection is read.</typeparam>
    /// <param name="context">The operation and the time.</param>
    /// <param name="principal">The caller's claims.</param>
    /// <param name="scope">The query record and whether it is restricted.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>Success, or <c>Error.Unauthorized</c> / <c>Error.Forbidden</c>.</returns>
    ValueTask<Result> CheckList<T>(ChangeContext context, ClaimsPrincipal principal, ReadScope scope, CancellationToken cancellationToken)
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => CheckList<T>(context, principal, cancellationToken);

    /// <summary>
    /// Whether the caller may run an operation (Tarol-Language N-47: an HTTP entry that is neither a change nor a read, so there is
    /// no aggregate): only grants by role apply. The default refuses (fail closed); <c>Tarol.Security</c> asks its role map for
    /// the input's type (<c>May&lt;TInput&gt;()</c>).
    /// </summary>
    /// <param name="input">The operation's input (its type is the action).</param>
    /// <param name="context">The operation context and the time.</param>
    /// <param name="principal">The caller's claims.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>Success, or <c>Error.Unauthorized</c> / <c>Error.Forbidden</c>.</returns>
    ValueTask<Result> CheckOperation(object input, ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
        => ValueTask.FromResult<Result>(principal?.Identity?.IsAuthenticated == true ? Error.Forbidden("Auth.Forbidden") : Error.Unauthorized("Auth.Required"));

    /// <summary>
    /// Whether anything could grant <paramref name="intent"/> (TN-43, VA-3): a role (or "authenticated") of the role map, or a row
    /// rule that may succeed it. Asked once per endpoint at startup; a <see langword="false"/> is an endpoint nobody may call
    /// (an error in Development, warning 1003 otherwise). <see langword="null"/> (the default): this authorization cannot tell.
    /// </summary>
    /// <param name="intent">The change input type, or <c>Read&lt;T&gt;</c> for a view, list or row query.</param>
    /// <param name="scope">The view or query record of a read; <see langword="null"/> for a change.</param>
    /// <returns>Whether it may be granted, or <see langword="null"/> when unknown.</returns>
    bool? MayBeGranted(Type intent, ReadScope? scope) => null;

    /// <summary>
    /// The registered row rules that judge a read of <paramref name="intent"/>'s aggregate. A row rule needs the loaded aggregate it
    /// names, so it never runs on a list, on a row computed in SQL or on another aggregate's view; the generated <c>MapChanges</c>
    /// asks at startup and refuses such an entry instead of leaving the rule silent. The default knows of none.
    /// </summary>
    /// <param name="intent">The read intent, <c>Read&lt;T&gt;</c>; <see langword="null"/>: the rules of any aggregate.</param>
    /// <param name="view">The view or query record: the rules for it alone; <see langword="null"/>: the rules for every read of the aggregate.</param>
    /// <returns>The rules' types.</returns>
    IReadOnlyList<Type> ReadRules(Type? intent, Type? view) => [];

    /// <summary>
    /// Whether anything could grant <paramref name="intent"/> to this caller, asked before the request's input is read (Workbook
    /// WS-26): a caller no role and no row rule could grant the entry to is refused without learning the input's rules. It sees
    /// neither the input nor the aggregate, so a <see langword="true"/> decides nothing: the check with both still runs.
    /// <see langword="null"/> (the default): this authorization cannot tell, the input is read first.
    /// </summary>
    /// <param name="intent">The input type of the change or operation.</param>
    /// <param name="principal">The caller's claims.</param>
    /// <returns>Whether it may be granted to the caller, or <see langword="null"/> when unknown.</returns>
    bool? MayBeGrantedTo(Type intent, ClaimsPrincipal principal) => null;

    /// <summary>
    /// Refuses an entry before its input is read when <see cref="MayBeGrantedTo"/> says nothing could grant it to the caller
    /// (WS-26); otherwise success, and the check with the input (and the aggregate) follows. <c>Tarol.Security</c> logs, counts
    /// and reports the refusal like every other.
    /// </summary>
    /// <param name="intent">The input type of the change or operation.</param>
    /// <param name="context">The operation context and the time.</param>
    /// <param name="principal">The caller's claims.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns>Success, or <c>Error.Unauthorized</c> / <c>Error.Forbidden</c>.</returns>
    ValueTask<Result> CheckEntry(Type intent, ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
        => ValueTask.FromResult<Result>(MayBeGrantedTo(intent, principal) is not false ? Result.Success()
            : principal?.Identity?.IsAuthenticated == true ? Error.Forbidden("Auth.Forbidden") : Error.Unauthorized("Auth.Required"));
}

/// <summary>
/// Which view, list or row query a read is for (TN-43, owner decision VA-2a): an unrestricted one is granted by <c>Read&lt;T&gt;</c>
/// or by its own <c>MayRead&lt;T, TView&gt;</c>; a <see cref="Restricted"/> one only by <c>MayRead&lt;T, TView&gt;</c>.
/// </summary>
/// <param name="View">The view or query record type.</param>
/// <param name="Restricted">Whether it needs its own grant (<c>[Endpoint(…, Restricted = true)]</c>).</param>
public readonly record struct ReadScope(Type View, bool Restricted)
{
    /// <summary>
    /// A sensitive read (TN-59, VA-4): every granted read is reported to the access observers, a 304 included (the person saw
    /// the data again), not only the denials. <c>[Endpoint(…, Sensitive = true)]</c> sets it.
    /// </summary>
    public bool Sensitive { get; init; }
}
