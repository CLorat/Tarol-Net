using Tarol.Results;

namespace Tarol.Persistence;

/// <summary>The failures an <see cref="IAggregateStore"/> append returns: <see cref="ErrorType.Conflict"/> (HTTP 409), or <see cref="InvalidText"/> (HTTP 400).</summary>
public static class StoreErrors
{
    /// <summary>The code of a version conflict.</summary>
    public const string VersionConflictCode = "Stream.VersionConflict";

    /// <summary>The code of a key that was stored meanwhile.</summary>
    public const string DuplicateKeyCode = "Idempotency.DuplicateKey";

    /// <summary>The code of a unique lookup key that belongs to another aggregate.</summary>
    public const string LookupTakenCode = "Lookup.Taken";

    /// <summary>The code of <see cref="KeyReused"/>.</summary>
    public const string KeyReusedCode = "Idempotency.KeyReused";

    /// <summary>The code of text with the character U+0000 (<see cref="InvalidText"/>).</summary>
    public const string NulTextCode = "Text.Nul";

    /// <summary>The code of text that starts like a sealed field (<see cref="InvalidText"/>).</summary>
    public const string ReservedTextCode = "Text.Reserved";

    /// <summary>
    /// The refusal (400) of text a store must not commit, with the JSON path of each member. A store calls it for every event
    /// payload and for the state, before it seals them: afterwards the text would be hidden.
    /// <see cref="NulTextCode"/>: PostgreSQL stores no U+0000, and sealed it would fail later, in every projection.
    /// <see cref="ReservedTextCode"/>: text that starts with <see cref="Envelope.Prefix"/> would read as a sealed field.
    /// </summary>
    /// <param name="json">The payload or the state as the serializer wrote it.</param>
    /// <param name="state">Whether it is a state: it may hold reserved text of events an older version stored, so only U+0000 is refused.</param>
    /// <returns>The violation, or <see langword="null"/> when the text can be stored.</returns>
    public static Invalid? InvalidText(ReadOnlySpan<byte> json, bool state = false) => StoredText.Check(json, reserved: !state);

    /// <summary>Someone else committed to the stream first (or it exists, for an expected version of 0).</summary>
    /// <param name="expected">The expected version.</param>
    /// <param name="actual">The stream's version.</param>
    /// <returns>The error.</returns>
    public static Error VersionConflict(long expected, long actual)
        => Error.Conflict(VersionConflictCode, $"expected version {expected}, found {actual}");

    /// <summary>The idempotency key was stored by a concurrent commit.</summary>
    /// <param name="key">The key.</param>
    /// <returns>The error.</returns>
    public static Error DuplicateKey(IdempotencyKey key) => Error.Conflict(DuplicateKeyCode, key.Key);

    /// <summary>A unique lookup key belongs to another aggregate.</summary>
    /// <param name="lookup">The lookup.</param>
    /// <param name="key">The key.</param>
    /// <returns>The error.</returns>
    public static Error LookupTaken(string lookup, string key) => Error.Conflict(LookupTakenCode, $"{lookup}: {key}");

    /// <summary>An idempotency key presented again for a different request (another fingerprint): 422, nothing replayed. The
    /// detail is the key only: the scope names the caller (<c>http:User:&lt;sub&gt;:…</c>) and stays in the log (BC-17).</summary>
    /// <param name="key">The key.</param>
    /// <returns>The error.</returns>
    public static Error KeyReused(IdempotencyKey key) => Error.UnprocessableEntity(KeyReusedCode, key.Key);

    /// <summary>Whether <paramref name="result"/> is a version conflict (the caller may reload and decide again).</summary>
    /// <param name="result">An append result.</param>
    /// <returns><see langword="true"/> for <see cref="VersionConflictCode"/>.</returns>
    public static bool IsVersionConflict(Result result)
        => result.TryGetValue(out Violation? violation) && violation is Error { Type: ErrorType.Conflict, Code: VersionConflictCode };

    /// <summary>Whether <paramref name="result"/> is a version conflict (an <see cref="IAggregateStore.Append{T}"/> result).</summary>
    /// <typeparam name="T">The success value (the commit's <see cref="GlobalPosition"/>).</typeparam>
    /// <param name="result">An append result.</param>
    /// <returns><see langword="true"/> for <see cref="VersionConflictCode"/>.</returns>
    public static bool IsVersionConflict<T>(Result<T> result)
        where T : notnull
        => result.TryGetValue(out Violation? violation) && violation is Error { Type: ErrorType.Conflict, Code: VersionConflictCode };
}
