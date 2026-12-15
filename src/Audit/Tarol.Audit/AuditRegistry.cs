using System.Text.Json;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Queries;

namespace Tarol.Audit;

/// <summary>
/// Which aggregates the change log covers (TN-64, AU-2: every event of each, every member unless <c>[NotAudited]</c>):
/// <c>AddAudit(a => a.Add&lt;Child&gt;().Add&lt;Guardian&gt;())</c>, or every aggregate of a module:
/// <c>AddAudit(a => a.AddModule(GeneratedModule.Module))</c>. The aggregates must be registered with the event codec.
/// </summary>
public sealed class AuditRegistry
{
    private readonly HashSet<string> _streamTypes = new(StringComparer.Ordinal);

    /// <summary>Audits every event of <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The aggregate.</typeparam>
    /// <returns>This registry.</returns>
    public AuditRegistry Add<T>()
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        _streamTypes.Add(T.StreamType);
        return this;
    }

    /// <summary>
    /// Audits every event of every aggregate <paramref name="module"/> registers with the event codec (Tarol Atlas 57): an
    /// aggregate added to the module later is audited without a change here. Leave one out with <see cref="Remove{T}"/>.
    /// </summary>
    /// <param name="module">The module, e.g. the generated <c>GeneratedModule.Module</c>.</param>
    /// <returns>This registry.</returns>
    /// <exception cref="InvalidOperationException">The module has aggregates but no JSON context (<see cref="TarolModule.Json"/>).</exception>
    public AuditRegistry AddModule(TarolModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (module.Aggregates is not { } aggregates)
            return this;
        if (module.Json is not { } json)
            throw new InvalidOperationException($"The module '{module.Name}' has no JSON context: AddModule reads its aggregates through a codec of its own.");
        // the module's own codec: its stream types, without the application's other modules
        var codec = new EventCodec(new JsonSerializerOptions { TypeInfoResolver = json });
        aggregates(codec);
        foreach (var streamType in codec.StreamTypes)
            _streamTypes.Add(streamType);
        return this;
    }

    /// <summary>Leaves <typeparamref name="T"/> out of the log again, e.g. an aggregate kept only for its stored events.</summary>
    /// <typeparam name="T">The aggregate.</typeparam>
    /// <returns>This registry.</returns>
    public AuditRegistry Remove<T>()
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        _streamTypes.Remove(T.StreamType);
        return this;
    }

    /// <summary>The audited stream types.</summary>
    public IReadOnlyCollection<string> StreamTypes => _streamTypes;

    /// <summary>
    /// The projection version (default 1): raise it to rebuild the log from the feed, e.g. after marking a member <c>[NotAudited]</c>.
    /// Reads and denials are kept across versions.
    /// </summary>
    public int Version { get; set; } = 1;

    /// <summary>How many days rows are kept (AU-4 (b): the log's own retention, configuration <c>Tarol:Audit:RetentionDays</c>); <see langword="null"/> = forever.</summary>
    public int? RetentionDays { get; set; }

    /// <summary>The host's batch size and poll interval.</summary>
    public ProjectionOptions Projection { get; } = new();
}
