using Tarol.Persistence;

namespace Tarol.Queries;

/// <summary>
/// Told by a <see cref="ProjectionHost"/> after it wrote a batch that changed rows (<see cref="ProjectionHost.Observers"/>;
/// <see cref="ProjectionsBuilder"/> gives every host the observers registered in DI). The UI push of findings
/// (<c>UiEventsBuilder.FindingsChanged</c> in <c>Tarol.Messaging.SignalR</c>) is one.
/// </summary>
/// <remarks>
/// Called on the host's loop after the checkpoint moved, once per written batch with changes: return at once (hand slow work,
/// such as a send, to a task of your own). An exception is logged and does not stop the projection. Only the process that runs
/// the batch is told: with a gate (<see cref="IProjectionGate"/>) that is the runner.
/// </remarks>
public interface IProjectionObserver
{
    /// <summary>A batch was written.</summary>
    /// <param name="written">The projection, the tenants of its changed rows and the batch's last position.</param>
    void Written(ProjectionWritten written);
}

/// <summary>What a <see cref="ProjectionHost"/> wrote in one batch (<see cref="IProjectionObserver.Written"/>). No row data.</summary>
/// <param name="Projection">The projection's name (<see cref="ProjectionAttribute.Name"/>).</param>
/// <param name="Version">The projection's version.</param>
/// <param name="Tenants">The tenants whose rows changed (<see cref="Guid.Empty"/> for rows without a tenant), each once; never
/// empty. A row projection names the tenants of the rows it changed and of the rows whose copies it refreshed; an SQL or other
/// projection, which reports only a count, those of every event of the batch.</param>
/// <param name="Position">The position of the batch's last event: a read with <c>Tarol-Read-After</c> at it sees the batch.</param>
/// <param name="State">The projection's state after the batch.</param>
public sealed record ProjectionWritten(string Projection, int Version, IReadOnlyCollection<Guid> Tenants, GlobalPosition Position, ProjectionState State);
