using Microsoft.Extensions.DependencyInjection;

namespace Tarol.Persistence;

/// <summary>
/// The clock of the infrastructure, apart from business time (N-24): polling waits, retry backoffs and leases of the outbox,
/// the job rows, the reaction and job workers, the projection hosts and the message bus. Business time (the registered
/// <see cref="TimeProvider"/>) still stamps events, decides when a scheduled reaction or a job is due and is what
/// <c>now</c> reads in a change. Register one with <see cref="TarolBuilder.UseInfrastructureTime"/>; without it the
/// infrastructure runs on business time, as before.
/// </summary>
/// <remarks>
/// A test or training installation that pauses, slows or jumps its business clock registers <see cref="TimeProvider.System"/>
/// here: a paused clock no longer stalls retries, and a jump no longer expires the lease of a reaction that is running.
/// </remarks>
public sealed class InfrastructureClock
{
    /// <summary>Creates the registration.</summary>
    /// <param name="time">The infrastructure's clock.</param>
    public InfrastructureClock(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        Time = time;
    }

    /// <summary>The infrastructure's clock.</summary>
    public TimeProvider Time { get; }

    /// <summary>
    /// The infrastructure's clock of a container: the registered <see cref="InfrastructureClock"/>, else the registered
    /// <see cref="TimeProvider"/>, else <see cref="TimeProvider.System"/>.
    /// </summary>
    /// <param name="services">The container.</param>
    /// <returns>The clock of polling, backoffs and leases.</returns>
    public static TimeProvider Of(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetService<InfrastructureClock>()?.Time ?? services.GetService<TimeProvider>() ?? TimeProvider.System;
    }
}
