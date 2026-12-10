using Tarol.Kernel;

namespace Tarol.Persistence;

/// <summary>
/// A reader an <c>[OnEvent&lt;T&gt;]</c> factory takes as its last parameter: a <b>reading reaction</b> (N-8), whose factory
/// returns an <c>IAsyncEnumerable</c> of changes, one per row it reads (e.g. <c>Tarol.Queries.QueryRows</c>: one change per
/// row of a query). The generated runner creates the reader for the row's event with <see cref="Create"/>: static, so the reader is
/// found without reflection.
/// </summary>
/// <typeparam name="TSelf">The reader.</typeparam>
public interface IReactionReader<TSelf>
    where TSelf : class, IReactionReader<TSelf>
{
    /// <summary>Creates the reader of one outbox row.</summary>
    /// <param name="services">The application's services (<c>ChangePipeline.Services</c>).</param>
    /// <param name="positioned">The row's event with its feed position (<see cref="GlobalPosition.Start"/> when the caller does not know it).</param>
    /// <returns>The reader.</returns>
    static abstract TSelf Create(IServiceProvider services, PositionedEvent positioned);
}

/// <summary>
/// A reader a <b>reading change</b> (N-35, <c>Tarol.Changes.IReads&lt;T, TReader, TData&gt;</c>) takes before it decides: e.g.
/// <c>Tarol.Queries.QueryRows</c>, to count the rows of a list that refer to the target ("a system is retired only when none of
/// its components is active"). The pipeline creates it for one run with <see cref="Create"/>: static, so the reader is found
/// without reflection.
/// </summary>
/// <typeparam name="TSelf">The reader.</typeparam>
public interface IChangeReader<TSelf>
    where TSelf : class, IChangeReader<TSelf>
{
    /// <summary>Creates the reader of one run of a change.</summary>
    /// <param name="services">The application's services (<c>ChangePipeline.Services</c>).</param>
    /// <param name="operation">The run's operation: its tenant scopes what the reader reads.</param>
    /// <returns>The reader.</returns>
    static abstract TSelf Create(IServiceProvider services, OperationContext operation);
}
