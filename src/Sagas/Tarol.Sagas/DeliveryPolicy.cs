using Tarol.Changes;
using Tarol.Results;

namespace Tarol.Sagas;

/// <summary>
/// The delivery policy of reactions (C-9, S-7, S-13; docs/architecture/sagas.md §3): any <c>Error.Conflict</c>, a
/// <c>NotFound</c> or a missing <c>[Read]</c> (422), an unavailable dependency or an exception retries with exponential
/// backoff; <c>Invalid</c>, <c>Forbidden</c>, <c>Unauthorized</c> and <c>Gone</c> are dead-lettered at once; a retry at
/// <see cref="MaxAttempts"/> is dead-lettered.
/// </summary>
public sealed record DeliveryPolicy
{
    private readonly int _maxAttempts = 10;
    private readonly TimeSpan _firstDelay = TimeSpan.FromSeconds(1);
    private readonly TimeSpan _maxDelay = TimeSpan.FromMinutes(5);
    private readonly TimeSpan _conflictDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>The attempt at which a retry becomes a dead letter (default 10: about 12 minutes of retries).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Less than 1.</exception>
    public int MaxAttempts
    {
        get => _maxAttempts;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxAttempts = value;
        }
    }

    /// <summary>The delay after the first failed attempt (default 1 s); it doubles per attempt.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not positive.</exception>
    public TimeSpan FirstDelay
    {
        get => _firstDelay;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            _firstDelay = value;
        }
    }

    /// <summary>The longest delay (default 5 min).</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not positive.</exception>
    public TimeSpan MaxDelay
    {
        get => _maxDelay;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            _maxDelay = value;
        }
    }

    /// <summary>
    /// The delay after a first attempt that lost a race for its stream (<c>Stream.VersionConflict</c>; default 50 ms, ±50 %
    /// jitter): the other writer has committed, so trying again at once most likely succeeds. Reactions that fan in on one
    /// stream run in parallel and conflict; with <see cref="FirstDelay"/> each loser waited a second for nothing (N-25).
    /// Later attempts, and every other conflict, back off from <see cref="FirstDelay"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Not positive.</exception>
    public TimeSpan ConflictDelay
    {
        get => _conflictDelay;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            _conflictDelay = value;
        }
    }

    /// <summary>The verdict for the pipeline's answer, before the attempt limit: <see cref="Delivery.Classify"/>, which
    /// webhooks and consumers share (moved to <c>Tarol.Changes</c> in step 10).</summary>
    /// <param name="result">What <see cref="ReactionSet.Run"/> returned.</param>
    /// <returns><see cref="Verdict.Done"/>, <see cref="Verdict.Retry"/> or <see cref="Verdict.Bury"/>.</returns>
    public static Verdict Classify(Result<ChangeOutcome> result) => Delivery.Classify(result);

    /// <summary>
    /// The delay after attempt <paramref name="attempt"/>: <see cref="FirstDelay"/> · 2^(attempt − 1), at most
    /// <see cref="MaxDelay"/>, with ±20 % jitter derived from (row, attempt), so it spreads retries yet is predictable in tests.
    /// </summary>
    /// <param name="rowId">The outbox row.</param>
    /// <param name="attempt">The attempt that failed (1 for the first).</param>
    /// <returns>The delay.</returns>
    public TimeSpan Backoff(long rowId, int attempt) => Backoff(rowId, attempt, versionConflict: false);

    /// <summary>
    /// The delay after attempt <paramref name="attempt"/>: after a first attempt that lost a version conflict
    /// <see cref="ConflictDelay"/> with ±50 % jitter, so the losers of one race spread out; otherwise
    /// <see cref="Backoff(long, int)"/>. Derived from (row, attempt), so it is predictable in tests.
    /// </summary>
    /// <param name="rowId">The outbox row.</param>
    /// <param name="attempt">The attempt that failed (1 for the first).</param>
    /// <param name="versionConflict">Whether it failed with <c>Stream.VersionConflict</c>.</param>
    /// <returns>The delay.</returns>
    public TimeSpan Backoff(long rowId, int attempt, bool versionConflict)
    {
        if (versionConflict && attempt <= 1)
            return TimeSpan.FromMilliseconds(Math.Min(ConflictDelay.TotalMilliseconds, MaxDelay.TotalMilliseconds) * (0.5 + Mix(rowId, attempt) / (double)uint.MaxValue));

        var exponential = FirstDelay.TotalMilliseconds * Math.Pow(2, Math.Clamp(attempt - 1, 0, 30));
        var capped = Math.Min(exponential, MaxDelay.TotalMilliseconds);
        var jitter = 0.8 + 0.4 * (Mix(rowId, attempt) / (double)uint.MaxValue);
        return TimeSpan.FromMilliseconds(capped * jitter);
    }

    private static uint Mix(long id, int attempt)
    {
        unchecked
        {
            var h = ((ulong)id * 0x9E3779B97F4A7C15UL) ^ ((ulong)attempt * 0xC2B2AE3D27D4EB4FUL);
            h ^= h >> 31;
            return (uint)((h * 0x94D049BB133111EBUL) >> 32);
        }
    }
}
