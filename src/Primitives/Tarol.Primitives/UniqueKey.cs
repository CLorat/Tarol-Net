using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tarol.Primitives;

/// <summary>
/// One <see cref="UniqueAttribute"/> of <typeparamref name="T"/>, as the generator writes it into <c>T.UniqueKeys</c>: its
/// name, the code of its conflict, its comparison and the key extraction. Stores claim <see cref="KeyOf"/> under
/// <see cref="Lookup"/> in the commit.
/// </summary>
/// <typeparam name="T">The aggregate root.</typeparam>
public sealed class UniqueKey<T>
    where T : AggregateRoot<T>, IAggregateRoot<T>
{
    private readonly Func<T, string?> _key;

    /// <summary>Creates the declaration (generated code; a test may build one by hand).</summary>
    /// <param name="name">The key's name, unique per aggregate.</param>
    /// <param name="error">The code of the conflict a taken key fails the commit with.</param>
    /// <param name="comparison">How keys are compared.</param>
    /// <param name="key">The raw key of an aggregate (<see cref="UniqueKey.Compose"/> of its members), or <see langword="null"/> when it claims none.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> or <paramref name="error"/> is empty.</exception>
    public UniqueKey(string name, string error, UniqueComparison comparison, Func<T, string?> key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        ArgumentNullException.ThrowIfNull(key);
        Name = name;
        Error = error;
        Comparison = comparison;
        Lookup = UniqueKey.LookupPrefix + name;
        _key = key;
    }

    /// <summary>The key's name (<see cref="UniqueAttribute.Name"/>).</summary>
    public string Name { get; }

    /// <summary>The code of the conflict (<see cref="UniqueAttribute.Error"/>).</summary>
    public string Error { get; }

    /// <summary>How keys are compared.</summary>
    public UniqueComparison Comparison { get; }

    /// <summary>The name of the stored claim: <c>unique:</c> + <see cref="Name"/> (the <c>lookup</c> column of the store).</summary>
    public string Lookup { get; }

    /// <summary>The key <paramref name="aggregate"/> claims after its events, normalized (<see cref="Normalize"/>); <see langword="null"/> for none.</summary>
    /// <param name="aggregate">The aggregate.</param>
    /// <returns>The stored key, or <see langword="null"/>.</returns>
    public string? KeyOf(T aggregate)
    {
        ArgumentNullException.ThrowIfNull(aggregate);
        return _key(aggregate) is { Length: > 0 } key ? Normalize(key) : null;
    }

    /// <summary>
    /// A raw key as the store keeps it: upper case (invariant) for <see cref="UniqueComparison.OrdinalIgnoreCase"/>, and a key
    /// longer than 128 characters as <c>sha256:</c> and the hex of its UTF-8 SHA-256, so any key fits the store's index.
    /// </summary>
    /// <param name="key">The raw key (<see cref="UniqueKey.Compose"/> for several members).</param>
    /// <returns>The stored key.</returns>
    public string Normalize(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (Comparison == UniqueComparison.OrdinalIgnoreCase)
            key = key.ToUpperInvariant();
        return key.Length <= UniqueKey.MaxPlainLength ? key : UniqueKey.HashPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    /// <summary>The conflict of a commit whose key belongs to another stream: <see cref="Error"/>, 409.</summary>
    /// <param name="key">The stored key.</param>
    /// <returns>The error; its detail names the key (its parts separated by <c> / </c>).</returns>
    public Results.Error Taken(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Results.Error.Conflict(Error, $"{Name}: {key.Replace(UniqueKey.Separator.ToString(), " / ", StringComparison.Ordinal)}");
    }
}

/// <summary>Composes the keys of <see cref="UniqueAttribute"/> (generated code, and callers of <c>Find</c> with a key of several members).</summary>
public static class UniqueKey
{
    /// <summary>The separator of a key's parts: U+001F (unit separator), which names and numbers do not contain.</summary>
    public const char Separator = '\u001F';

    /// <summary>The prefix of a stored claim's name (<see cref="UniqueKey{T}.Lookup"/>).</summary>
    public const string LookupPrefix = "unique:";

    internal const int MaxPlainLength = 128;
    internal const string HashPrefix = "sha256:";

    /// <summary>A key of several parts: the parts joined with <see cref="Separator"/>; <see langword="null"/> when any part is empty or <see langword="null"/>.</summary>
    /// <param name="parts">The members' values (<see cref="Part{TValue}"/>), in the declared order.</param>
    /// <returns>The raw key, or <see langword="null"/>.</returns>
    public static string? Compose(params ReadOnlySpan<string?> parts)
    {
        if (parts.Length == 0)
            return null;
        foreach (var part in parts)
        {
            if (string.IsNullOrEmpty(part))
                return null;
        }
        return parts.Length == 1 ? parts[0] : string.Join(Separator, parts!);
    }

    /// <summary>A member's value as a key part: a string as it is, a formattable value (<c>Id&lt;T&gt;</c>, numbers, enums) in the invariant culture, anything else by <see cref="object.ToString"/>.</summary>
    /// <typeparam name="TValue">The member's type.</typeparam>
    /// <param name="value">The value.</param>
    /// <returns>The part, or <see langword="null"/>.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static string? Part<TValue>(TValue value) => value switch
    {
        null => null,
        string s => s,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}
