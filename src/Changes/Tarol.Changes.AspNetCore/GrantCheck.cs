using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tarol.Changes.AspNetCore;

public sealed partial class ChangeEndpoints
{
    /// <summary>
    /// Reports an endpoint nobody may call (TN-43, VA-3): the generated <c>MapChanges</c> asks once per authorized entry whether
    /// <see cref="IChangeAuthorization.MayBeGranted"/> could grant its intent. In Development a <see langword="false"/> stops the
    /// host (<see cref="InvalidOperationException"/>); otherwise it is warning 1003. An authorization that cannot tell answers nothing.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="intent">The change input type, or <c>Read&lt;T&gt;</c>.</param>
    /// <param name="scope">The view or query record of a read; <see langword="null"/> for a change.</param>
    /// <param name="entry">The entry as the message names it, e.g. <c>list MyNotifications</c>.</param>
    /// <returns>Whether it may be granted (<see langword="true"/> when unknown).</returns>
    /// <exception cref="InvalidOperationException">In Development: nothing grants the entry.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static bool Granted(IServiceProvider services, Type intent, ReadScope? scope, string entry)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(intent);
        if (services.GetService<IChangeAuthorization>()?.MayBeGranted(intent, scope) is not false)
            return true;
        var needs = scope is { } read
            ? read.Restricted ? $"MayRead<{Aggregate(intent)}, {read.View.Name}>()" : $"{Name(intent)} (or MayRead<{Aggregate(intent)}, {read.View.Name}>())"
            : Name(intent);
        var message = $"The {entry} needs {needs}; no role and no row rule grants it, so every call is refused with 403. Grant it in the role map (AddSecurity) or add a row rule.";
        if (services.GetService<IHostEnvironment>()?.IsDevelopment() == true)
            throw new InvalidOperationException(message + " (This check stops the host in Development only; elsewhere it is warning 1003.)");
        var log = services.GetService<ILoggerFactory>()?.CreateLogger("Tarol.Security.Grants");
        if (log is not null)
            LogUngranted(log, message);
        return false;
    }

    /// <summary>
    /// Refuses at startup a view with a <c>ViewHandler</c> that names another aggregate: the rule sees only the aggregate it names,
    /// so it would be silent and the view open.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="intent">The read intent, <c>Read&lt;T&gt;</c>.</param>
    /// <param name="view">The view record.</param>
    /// <exception cref="InvalidOperationException">A row rule for the view that can never run is registered.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void RequireViewRules(IServiceProvider services, Type intent, Type view)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(view);
        if (services.GetService<IChangeAuthorization>() is { } authorization)
            RefuseOtherAggregates(authorization, intent, view, "view");
    }

    /// <summary>
    /// Refuses at startup a list with a row rule of its own: a rule judges one loaded aggregate and never runs on a list, so a
    /// <c>ViewHandler</c> for it, of any aggregate, would be silent. (<c>Read&lt;T&gt;</c> rules are not about the list; they judge the
    /// aggregate's views.)
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="query">The list query record.</param>
    /// <exception cref="InvalidOperationException">A row rule for the list is registered.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void RequireListRules(IServiceProvider services, Type query)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(query);
        if (services.GetService<IChangeAuthorization>()?.ReadRules(null, query) is { Count: > 0 } rules)
            throw new InvalidOperationException(
                $"The list {query.Name} has the row rule {Names(rules)}, which can never run: a row rule judges one loaded aggregate, a list loads none. Restrict the rows with an IListScope<{query.Name}> and remove the rule.");
    }

    /// <summary>
    /// Refuses at startup a row query whose row rules can never run: a rule for the query that names another aggregate, and every
    /// rule for a row of an SQL projection, which no aggregate backs. There the aggregate's <c>Read&lt;T&gt;</c> rules are refused too,
    /// unless an <see cref="IListScope{TQuery}"/> decides for the row (<see cref="Tarol.Queries.ListScope.All"/> when they do not
    /// concern it).
    /// </summary>
    /// <typeparam name="TQuery">The row query record.</typeparam>
    /// <typeparam name="TRow">The projection's row record.</typeparam>
    /// <param name="services">The application's services.</param>
    /// <param name="intent">The read intent, <c>Read&lt;T&gt;</c>.</param>
    /// <exception cref="InvalidOperationException">A registered row rule can never run for the row.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void RequireRowRules<TQuery, TRow>(IServiceProvider services, Type intent)
        where TQuery : class
        where TRow : class, Tarol.Queries.IProjection<TRow>
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(intent);
        if (services.GetService<IChangeAuthorization>() is not { } authorization)
            return;
        if (!TRow.Sql)
        {
            RefuseOtherAggregates(authorization, intent, typeof(TQuery), "row query");
            return;
        }
        var query = typeof(TQuery).Name;
        var why = $"which can never run: a row of the projection '{TRow.Name}' is computed in SQL, so there is no aggregate to judge.";
        if (authorization.ReadRules(null, typeof(TQuery)) is { Count: > 0 } own)
            throw new InvalidOperationException($"The row query {query} has the row rule {Names(own)}, {why} Restrict the row with an IListScope<{query}> and remove the rule.");
        if (authorization.ReadRules(intent, null) is { Count: > 0 } rules && !HasScope<TQuery>(services, required: false))
            throw new InvalidOperationException(
                $"The row query {query} needs {Name(intent)}, whose reads have the row rule {Names(rules)}, {why} Register an IListScope<{query}> that says which rows the caller may read (ListScope.All when the rule does not concern them).");
    }

    // a rule for the view that is not one of its aggregate's
    private static void RefuseOtherAggregates(IChangeAuthorization authorization, Type intent, Type view, string kind)
    {
        Type[] others = [.. authorization.ReadRules(null, view).Except(authorization.ReadRules(intent, view))];
        if (others.Length > 0)
            throw new InvalidOperationException(
                $"The {kind} {view.Name} reads {Aggregate(intent)}, but its row rule {Names(others)} judges another aggregate and can never run. Derive it from ViewHandler<{view.Name}, {Aggregate(intent)}>.");
    }

    private static string Names(IReadOnlyList<Type> rules) => string.Join(", ", rules.Select(Name));

    [LoggerMessage(EventId = 1003, Level = LogLevel.Warning, Message = "{Message}")]
    private static partial void LogUngranted(ILogger logger, string message);

    private static string Name(Type type)
        => type.IsGenericType ? $"{type.Name[..type.Name.IndexOf('`', StringComparison.Ordinal)]}<{string.Join(", ", type.GetGenericArguments().Select(Name))}>" : type.Name;

    private static string Aggregate(Type read) => read.IsGenericType ? Name(read.GetGenericArguments()[0]) : read.Name;
}
