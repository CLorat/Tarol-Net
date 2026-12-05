using Tarol.Primitives;
using Tarol.Results;

namespace Tarol.Persistence;

/// <summary>
/// The unique lookups of a store: a key function per (aggregate, name), evaluated on every commit (C-16, P-8). Define them
/// once and pass the same instance to the in-memory and the Npgsql store, so tests and production refuse the same keys.
/// <code>
/// var lookups = new StoreLookups().Define&lt;Auction&gt;("lot", a => a.Lot);
/// </code>
/// </summary>
/// <remarks>
/// An empty or <see langword="null"/> key is not indexed. Define everything before the store is used. The keys an aggregate
/// declares with <c>[Unique]</c> (<c>T.UniqueKeys</c>, C-16) are lookups too, named <c>unique:&lt;Name&gt;</c>: nothing to define,
/// and a taken one fails the commit with the declared error instead of <see cref="StoreErrors.LookupTaken"/>.
/// </remarks>
public sealed class StoreLookups
{
    private readonly Lock _gate = new();
    private volatile Dictionary<Type, (string Name, Func<object, string?> KeyOf)[]> _byType = [];
    private volatile HashSet<(Type, string)> _personal = [];
    private volatile HashSet<(string, string)> _personalByStream = [];

    /// <summary>Defines a unique lookup of <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <param name="name">The lookup's name, used by <see cref="IAggregateReader.Find{T}"/>.</param>
    /// <param name="key">The key of an aggregate after its events, or <see langword="null"/> for none.</param>
    /// <returns>This instance.</returns>
    /// <exception cref="InvalidOperationException">A lookup of that name is already defined for <typeparamref name="T"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> starts with <c>unique:</c> (the names of <c>[Unique]</c> keys).</exception>
    public StoreLookups Define<T>(string name, Func<T, string?> key)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(key);
        if (name.StartsWith(UniqueKey.LookupPrefix, StringComparison.Ordinal))
            throw new ArgumentException($"The lookup name '{name}' is reserved: '{UniqueKey.LookupPrefix}' names the keys of [Unique].", nameof(name));
        lock (_gate)
        {
            var existing = _byType.GetValueOrDefault(typeof(T)) ?? [];
            if (existing.Any(l => l.Name == name))
                throw new InvalidOperationException($"The lookup '{name}' of {typeof(T).Name} is already defined.");
            _byType = new Dictionary<Type, (string, Func<object, string?>)[]>(_byType)
            {
                [typeof(T)] = [.. existing, (name, aggregate => key((T)aggregate))],
            };
        }
        return this;
    }

    /// <summary>
    /// Defines a unique lookup over a personal value (an email, a phone number; DP-5): the store keeps a blind index, an
    /// HMAC-SHA256 of the key under the tenant's lookup key (<see cref="IKeyStore.BlindIndex"/>), never the value, and
    /// <c>Find</c> hashes the same way. Erasing the tenant makes it unfindable; erasing a subject deletes its rows.
    /// </summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <param name="name">The lookup's name.</param>
    /// <param name="key">The key of an aggregate, normalized as callers of <c>Find</c> will pass it (e.g. lowercase), or <see langword="null"/>.</param>
    /// <returns>These lookups.</returns>
    /// <exception cref="InvalidOperationException">A lookup of that name is defined for <typeparamref name="T"/> already.</exception>
    public StoreLookups DefinePersonal<T>(string name, Func<T, string?> key)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        Define(name, key);
        lock (_gate)
        {
            _personal = [.. _personal, (typeof(T), name)];
            _personalByStream = [.. _personalByStream, (T.StreamType, name)];
        }
        return this;
    }

    /// <summary>Whether a lookup was defined with <see cref="DefinePersonal{T}"/> (its keys are blind indexes).</summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <param name="name">The lookup's name.</param>
    /// <returns><see langword="true"/> for a personal lookup.</returns>
    public bool IsPersonal<T>(string name)
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => _personal.Contains((typeof(T), name));

    /// <summary>Whether a lookup of a stream type was defined with <see cref="DefinePersonal{T}"/>.</summary>
    /// <param name="streamType">The stream type.</param>
    /// <param name="name">The lookup's name.</param>
    /// <returns><see langword="true"/> for a personal lookup.</returns>
    public bool IsPersonal(string streamType, string name) => _personalByStream.Contains((streamType, name));

    /// <summary>The personal lookups of a stream type.</summary>
    /// <param name="streamType">The stream type.</param>
    /// <returns>Their names.</returns>
    public IReadOnlyCollection<string> PersonalOf(string streamType) => [.. _personalByStream.Where(p => p.Item1 == streamType).Select(static p => p.Item2)];

    /// <summary>Whether <typeparamref name="T"/> has a personal lookup.</summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <returns><see langword="true"/> when it has one.</returns>
    public bool HasPersonal<T>()
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => _personal.Any(static p => p.Item1 == typeof(T));

    /// <summary>Whether <paramref name="name"/> is defined for <typeparamref name="T"/>: a defined lookup, or the <c>Name</c> of one of its <c>[Unique]</c> keys.</summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <param name="name">The lookup's name.</param>
    /// <returns>The answer.</returns>
    public bool IsDefined<T>(string name)
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => _byType.GetValueOrDefault(typeof(T)) is { } lookups && lookups.Any(l => l.Name == name) || Unique<T>(name) is not null;

    /// <summary>
    /// The stored form of a <see cref="IAggregateReader.Find{T}"/> argument: for the <c>Name</c> of a <c>[Unique]</c> key, its
    /// claim's lookup (<c>unique:&lt;Name&gt;</c>) and the key normalized as the store keeps it (<see cref="UniqueKey{T}.Normalize"/>;
    /// a key of several members is <see cref="UniqueKey.Compose"/> of their values); any other lookup as it is.
    /// </summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <param name="lookup">The lookup's name.</param>
    /// <param name="key">The key.</param>
    /// <returns>The stored lookup and key.</returns>
    public static (string Lookup, string Key) Stored<T>(string lookup, string key)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(key);
        return Unique<T>(lookup) is { } unique ? (unique.Lookup, unique.Normalize(key)) : (lookup, key);
    }

    /// <summary>
    /// The refusal of a commit whose key for <paramref name="lookup"/> belongs to another stream: the declared error of a
    /// <c>[Unique]</c> key (<see cref="UniqueKey{T}.Taken"/>), else <see cref="StoreErrors.LookupTaken"/>. Both are 409.
    /// </summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <param name="lookup">The stored lookup (<see cref="KeysOf{T}"/>).</param>
    /// <param name="key">The stored key.</param>
    /// <returns>The error.</returns>
    public static Error Taken<T>(string lookup, string key)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(key);
        foreach (var unique in T.UniqueKeys)
        {
            if (unique.Lookup == lookup)
                return unique.Taken(key);
        }
        return StoreErrors.LookupTaken(lookup, key);
    }

    /// <summary>
    /// Every lookup key of <paramref name="aggregate"/>: the defined lookups, then its <c>[Unique]</c> keys under
    /// <c>unique:&lt;Name&gt;</c> (<see cref="UniqueKey{T}.KeyOf"/>); an empty key, or a key released by the aggregate's state,
    /// is returned as <see langword="null"/>.
    /// </summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <param name="aggregate">The aggregate after its uncommitted events.</param>
    /// <returns>(lookup name, key or <see langword="null"/>) per lookup.</returns>
    public IReadOnlyList<(string Lookup, string? Key)> KeysOf<T>(T aggregate)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        var lookups = _byType.GetValueOrDefault(typeof(T)) ?? [];
        var uniques = T.UniqueKeys;
        if (lookups.Length == 0 && uniques.Count == 0)
            return [];
        var keys = new (string, string?)[lookups.Length + uniques.Count];
        for (var i = 0; i < lookups.Length; i++)
            keys[i] = (lookups[i].Name, lookups[i].KeyOf(aggregate) is { Length: > 0 } k ? k : null);
        for (var i = 0; i < uniques.Count; i++)
            keys[lookups.Length + i] = (uniques[i].Lookup, uniques[i].KeyOf(aggregate));
        return keys;
    }

    private static UniqueKey<T>? Unique<T>(string name)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        foreach (var unique in T.UniqueKeys)
        {
            if (unique.Name == name)
                return unique;
        }
        return null;
    }
}
