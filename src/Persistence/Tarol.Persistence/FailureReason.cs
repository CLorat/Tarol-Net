namespace Tarol.Persistence;

/// <summary>
/// The reason a store records with a failed run (<see cref="IOutbox.Retry"/>, <see cref="IOutbox.Bury"/>, the job rows, the message
/// dead letters, an unfinished seed). It often quotes text of a user or of another system (<c>'a\0b' was not in a correct
/// format</c>), and a database does not keep every string: PostgreSQL refuses U+0000 and half a surrogate pair. A reason that
/// cannot be written must not keep the failure itself from being recorded, so every store cleans it first.
/// </summary>
/// <example>
/// <code>
/// command.Parameters.Add(new NpgsqlParameter { Value = FailureReason.Storable(reason) });      // in an IOutbox of your own
/// </code>
/// </example>
public static class FailureReason
{
    /// <summary>The most characters <see cref="Storable"/> keeps; the end of a longer reason is replaced by <c>…</c>.</summary>
    public const int MaxLength = 4000;

    /// <summary>
    /// <paramref name="reason"/> as a store can keep it: control characters (but tab and line breaks) and halves of surrogate
    /// pairs are replaced by U+FFFD, and it is at most <see cref="MaxLength"/> characters long.
    /// </summary>
    /// <param name="reason">The reason.</param>
    /// <returns>The same string when there is nothing to replace.</returns>
    public static string Storable(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (reason.Length > MaxLength)
            reason = string.Concat(reason.AsSpan(0, MaxLength - 1), "…");                  // half a pair at the cut is replaced below
        char[]? cleaned = null;
        for (var i = 0; i < reason.Length; i++)
        {
            if (char.IsHighSurrogate(reason[i]) && i + 1 < reason.Length && char.IsLowSurrogate(reason[i + 1]))
                i++;
            else if (char.IsSurrogate(reason[i]) || (char.IsControl(reason[i]) && reason[i] is not ('\t' or '\n' or '\r')))
                (cleaned ??= reason.ToCharArray())[i] = '\uFFFD';
        }
        return cleaned is null ? reason : new string(cleaned);
    }
}
