using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Tarol.Persistence;

/// <summary>
/// Which loaded aggregates lost values to an erasure. An erasure changes what an aggregate says without a new version, so whoever takes
/// the version for the content (an <c>ETag</c>) has to ask. The Tarol stores mark what they load; a store of your own should do the same.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Advanced)]
public static class ErasedValues
{
    private static readonly ConditionalWeakTable<object, object> Marked = [];

    /// <summary>Marks a loaded aggregate when one of the keys it was opened with is erased.</summary>
    /// <param name="aggregate">The aggregate.</param>
    /// <param name="keys">The keys its state or its events were opened with; <see langword="null"/> when nothing was sealed.</param>
    public static void Mark(object aggregate, KeyRing? keys)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        if (keys is not null && In(keys).Any())
            Marked.AddOrUpdate(aggregate, Marked);
    }

    /// <summary>Whether a loaded aggregate held values that are erased now.</summary>
    /// <param name="aggregate">The aggregate.</param>
    /// <returns><see langword="true"/> when its version does not tell its content.</returns>
    public static bool In(object aggregate)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        return Marked.TryGetValue(aggregate, out _);
    }

    /// <summary>The erased subjects of a key ring.</summary>
    /// <param name="keys">The ring.</param>
    /// <returns>Their ids.</returns>
    public static IEnumerable<Guid> In(KeyRing keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return keys.Subjects.Where(s => keys.TryGet(s, out var key) && key.IsErased);
    }
}
