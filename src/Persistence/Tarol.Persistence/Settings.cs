using System.Buffers;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Tarol.Persistence;

/// <summary>What a setting holds.</summary>
public enum SettingKind
{
    /// <summary>A line of text.</summary>
    Text,

    /// <summary>A whole number.</summary>
    Number,

    /// <summary><c>true</c> or <c>false</c>.</summary>
    Switch,

    /// <summary>A password: sealed with the store's keys, never shown again.</summary>
    Secret,
}

/// <summary>
/// A technical setting an administrator may change while the application runs (<see cref="TarolSettings"/>). Register it as a singleton; its
/// key is also its configuration key.
/// </summary>
public sealed class SettingDefinition
{
    /// <summary>The longest value.</summary>
    public const int MaxLength = 320;

    /// <summary>Creates the definition.</summary>
    /// <param name="key">The configuration key, e.g. <c>Tarol:Mail:Host</c>; what stands before the last colon is its group.</param>
    /// <param name="kind">What it holds.</param>
    /// <exception cref="ArgumentException">The key has no group.</exception>
    public SettingDefinition(string key, SettingKind kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var colon = key.LastIndexOf(':');
        if (colon <= 0 || colon == key.Length - 1)
            throw new ArgumentException($"'{key}' names no group: a setting's key is <group>:<name>.", nameof(key));
        Key = key;
        Kind = kind;
        Group = key[..colon];
    }

    /// <summary>The configuration key.</summary>
    public string Key { get; }

    /// <summary>What it holds.</summary>
    public SettingKind Kind { get; }

    /// <summary>The settings that belong together, e.g. <c>Tarol:Mail</c>.</summary>
    public string Group { get; }

    /// <summary>What holds while nobody set it, to show; <see langword="null"/> for nothing.</summary>
    public string? Default { get; init; }

    /// <summary>The smallest number.</summary>
    public long Min { get; init; }

    /// <summary>The largest number.</summary>
    public long Max { get; init; } = int.MaxValue;

    /// <summary>Whether 0 is accepted below <see cref="Min"/> and turns the thing off.</summary>
    public bool ZeroTurnsOff { get; init; }

    /// <summary>A further check of a value; <see langword="null"/> for none.</summary>
    public Func<string, bool>? Check { get; init; }

    /// <summary>For a <see cref="SettingKind.Secret"/>: the keys that say where it goes. Whoever changes one enters the secret again, so nobody can have it sent elsewhere.</summary>
    public IReadOnlyList<string> SentTo { get; init; } = [];

    /// <summary>Whether the application's code decided the group: nobody can change it then.</summary>
    public bool Fixed { get; init; }

    /// <summary>Whether a value may be stored.</summary>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> when it may.</returns>
    public bool Accepts(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length is 0 or > MaxLength || value.Any(char.IsControl))
            return false;
        var fits = Kind switch
        {
            SettingKind.Number => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && ((n >= Min && n <= Max) || (n == 0 && ZeroTurnsOff)),
            SettingKind.Switch => value is "true" or "false",
            _ => true,
        };
        return fits && Check?.Invoke(value) != false;
    }
}

/// <summary>Tries a group of settings out, e.g. sends a mail to the administrator. Register it as a singleton.</summary>
/// <param name="Group">The group.</param>
/// <param name="Run">Does it for the administrator; answers what went wrong, or <see langword="null"/>.</param>
public sealed record SettingTest(string Group, Func<IServiceProvider, ClaimsPrincipal, CancellationToken, Task<string?>> Run);

/// <summary>A value an administrator set.</summary>
/// <param name="Key">The setting.</param>
/// <param name="Value">The value; a secret's envelope.</param>
/// <param name="ChangedBy">Who set it.</param>
/// <param name="ChangedAt">When.</param>
public sealed record StoredSetting(string Key, string Value, string ChangedBy, DateTimeOffset ChangedAt);

/// <summary>Where the values are kept, for the whole installation (not per tenant).</summary>
public interface ISettingStore
{
    /// <summary>Every stored value.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The values.</returns>
    ValueTask<IReadOnlyList<StoredSetting>> All(CancellationToken cancellationToken);

    /// <summary>Stores all of the values or none, and records who changed what; a secret's value is not recorded.</summary>
    /// <param name="values">The values by key; <see langword="null"/> removes one.</param>
    /// <param name="secrets">The keys whose values are secrets.</param>
    /// <param name="actor">Who changes them.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task.</returns>
    ValueTask Save(IReadOnlyDictionary<string, string?> values, IReadOnlySet<string> secrets, string actor, CancellationToken cancellationToken);
}

/// <summary>An <see cref="ISettingStore"/> in the process.</summary>
/// <param name="time">The clock.</param>
public sealed class InMemorySettingStore(TimeProvider time) : ISettingStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, StoredSetting> _values = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<StoredSetting>> All(CancellationToken cancellationToken)
    {
        lock (_gate)
            return ValueTask.FromResult<IReadOnlyList<StoredSetting>>([.. _values.Values]);
    }

    /// <inheritdoc />
    public ValueTask Save(IReadOnlyDictionary<string, string?> values, IReadOnlySet<string> secrets, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        lock (_gate)
            foreach (var (key, value) in values)
                if (value is null)
                    _values.Remove(key);
                else if (!_values.TryGetValue(key, out var old) || old.Value != value)
                    _values[key] = new StoredSetting(key, value, actor, time.GetUtcNow());
        return ValueTask.CompletedTask;
    }
}

/// <summary>Who decided a setting's value.</summary>
public enum SettingSource
{
    /// <summary>Nobody: the default holds.</summary>
    Default,

    /// <summary>The deployment (configuration or code); it can't be changed here.</summary>
    Deployment,

    /// <summary>An administrator.</summary>
    Admin,
}

/// <summary>A setting as an administrator sees it.</summary>
/// <param name="Definition">What it is.</param>
/// <param name="Source">Who decided the value.</param>
/// <param name="Value">The value, also the deployment's default; <see langword="null"/> for none and for a secret.</param>
/// <param name="Default">What holds while no administrator set it: the configuration's value, else the definition's; <see langword="null"/> for a secret.</param>
/// <param name="IsSet">Whether an administrator or a locking deployment set it, also a secret.</param>
/// <param name="Locked">Whether the deployment decided its group.</param>
/// <param name="ChangedBy">Who set it.</param>
/// <param name="ChangedAt">When.</param>
public sealed record SettingState(SettingDefinition Definition, SettingSource Source, string? Value, string? Default, bool IsSet, bool Locked, string? ChangedBy, DateTimeOffset? ChangedAt);

/// <summary>Why a change of settings was refused; nothing of it was stored.</summary>
/// <param name="Code">One of the codes of <see cref="TarolSettings"/>.</param>
/// <param name="Key">The setting.</param>
public sealed record SettingRefusal(string Code, string Key);

/// <summary>
/// The technical settings an administrator may change while the application runs (<see cref="TarolBuilder.AddAdminSettings"/>): the registered
/// <see cref="SettingDefinition"/>s. A value in the deployment's configuration is the default, and an administrator's goes before it. Only a
/// group with a secret is all the deployment's or all the administrator's: once the configuration names one of its settings it is locked, so
/// nobody can have the deployment's password sent elsewhere. Values are read from the store each time, so a change holds in every process at once; read them where they are used, not on hot paths.
/// </summary>
public sealed class TarolSettings
{
    /// <summary>The setting does not exist.</summary>
    public const string UnknownCode = "Settings.Unknown";

    /// <summary>The value does not fit.</summary>
    public const string ValueCode = "Settings.Value";

    /// <summary>The deployment decided the group.</summary>
    public const string LockedCode = "Settings.Locked";

    /// <summary>The secret has to be entered again, as it would go elsewhere.</summary>
    public const string SecretAgainCode = "Settings.SecretAgain";

    /// <summary>The store has no keys to seal a secret with.</summary>
    public const string NoKeyStoreCode = "Settings.NoKeyStore";

    // whose key seals the secrets: no data subject, so no erasure of a person reaches it
    private static readonly Guid Subject = Guid.Parse("0193f000-0000-7000-8000-5e7716950001");

    private readonly ISettingStore _store;
    private readonly IConfiguration? _configuration;
    private readonly IKeyStore? _keys;
    private readonly Dictionary<string, SettingDefinition> _definitions;

    /// <summary>Creates the settings.</summary>
    /// <param name="definitions">What can be set.</param>
    /// <param name="store">Where the values are kept.</param>
    /// <param name="configuration">The deployment's values.</param>
    /// <param name="keys">Seals the secrets; without it none can be stored.</param>
    public TarolSettings(IEnumerable<SettingDefinition> definitions, ISettingStore store, IConfiguration? configuration = null, IKeyStore? keys = null)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(store);
        _definitions = definitions.ToDictionary(static d => d.Key, StringComparer.Ordinal);
        _store = store;
        _configuration = configuration;
        _keys = keys;
    }

    /// <summary>Whether the deployment decided the group: the code fixed it, or it has a secret and the configuration names one of its settings.</summary>
    /// <param name="group">The group.</param>
    /// <returns><see langword="true"/> when nobody can change it here.</returns>
    public bool IsLocked(string group)
    {
        var all = _definitions.Values.Where(d => d.Group == group).ToArray();
        return all.Any(static d => d.Fixed) || (all.Any(static d => d.Kind == SettingKind.Secret) && all.Any(d => Configured(d) is not null));
    }

    private string? Configured(SettingDefinition d) => _configuration?[d.Key] is { Length: > 0 } value ? value : null;

    /// <summary>The values of a group that were set, by key; secrets in plain text. For the code that uses them.</summary>
    /// <param name="group">The group, e.g. <c>Tarol:Mail</c>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The values; a setting nobody set is missing.</returns>
    /// <exception cref="InvalidOperationException">A stored secret can't be opened: its key is gone.</exception>
    public async ValueTask<IReadOnlyDictionary<string, string>> Values(string group, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var asked = _definitions.Values.Where(d => d.Group == group).ToArray();
        foreach (var d in asked)
            if (Configured(d) is { } value)
                values[d.Key] = value;
        if (IsLocked(group))
            return values;
        foreach (var stored in await _store.All(cancellationToken).ConfigureAwait(false))
            if (_definitions.TryGetValue(stored.Key, out var d) && d.Group == group)
                values[stored.Key] = d.Kind == SettingKind.Secret ? await Open(stored, cancellationToken).ConfigureAwait(false) : stored.Value;
        return values;
    }

    /// <summary>Every setting as an administrator sees it, by key. Secrets are not in it.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The settings.</returns>
    public async ValueTask<IReadOnlyList<SettingState>> List(CancellationToken cancellationToken)
    {
        var stored = (await _store.All(cancellationToken).ConfigureAwait(false)).ToDictionary(static s => s.Key, StringComparer.Ordinal);
        return [.. _definitions.Values.OrderBy(static d => d.Key, StringComparer.Ordinal).Select(d =>
        {
            var secret = d.Kind == SettingKind.Secret;
            if (IsLocked(d.Group))
            {
                var value = Configured(d);
                return new SettingState(d, value is null && !d.Fixed ? SettingSource.Default : SettingSource.Deployment, secret ? null : value, secret ? null : d.Default, value is not null, true, null, null);
            }
            // a default of the deployment's, e.g. how long users are remembered, is no secret: a group with one is locked by it
            var fallback = secret ? null : Configured(d) ?? d.Default;
            return stored.TryGetValue(d.Key, out var s)
                ? new SettingState(d, SettingSource.Admin, secret ? null : s.Value, fallback, true, false, s.ChangedBy, s.ChangedAt)
                : new SettingState(d, SettingSource.Default, Configured(d), fallback, false, false, null, null);
        })];
    }

    /// <summary>Changes settings, all of them or none.</summary>
    /// <param name="values">The new values by key; an empty one or <see langword="null"/> goes back to the default.</param>
    /// <param name="actor">Who changes them.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Why not, or <see langword="null"/> when they are stored.</returns>
    public async ValueTask<SettingRefusal?> Change(IReadOnlyDictionary<string, string?> values, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        values = values.ToDictionary(static v => v.Key, static v => v.Value is { Length: > 0 } value ? value : null, StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            if (!_definitions.TryGetValue(key, out var d))
                return new SettingRefusal(UnknownCode, key);
            if (IsLocked(d.Group))
                return new SettingRefusal(LockedCode, key);
            if (value is not null && !d.Accepts(value))
                return new SettingRefusal(ValueCode, key);
            if (value is not null && d.Kind == SettingKind.Secret && _keys is null)
                return new SettingRefusal(NoKeyStoreCode, key);
        }
        var stored = (await _store.All(cancellationToken).ConfigureAwait(false)).ToDictionary(static s => s.Key, static s => s.Value, StringComparer.Ordinal);
        foreach (var secret in _definitions.Values.Where(d => d.Kind == SettingKind.Secret && stored.ContainsKey(d.Key) && !values.ContainsKey(d.Key)))
            if (secret.SentTo.Any(k => values.TryGetValue(k, out var next) && next != stored.GetValueOrDefault(k)))
                return new SettingRefusal(SecretAgainCode, secret.Key);
        var kept = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
            kept[key] = value is not null && _definitions[key].Kind == SettingKind.Secret ? await Seal(value, cancellationToken).ConfigureAwait(false) : value;
        await _store.Save(kept, _definitions.Values.Where(static d => d.Kind == SettingKind.Secret).Select(static d => d.Key).ToHashSet(StringComparer.Ordinal), actor, cancellationToken)
            .ConfigureAwait(false);
        return null;
    }

    private async ValueTask<string> Seal(string value, CancellationToken cancellationToken)
    {
        var ring = await _keys!.Keys(Guid.Empty, [Subject], create: true, cancellationToken).ConfigureAwait(false);
        if (!ring.TryGet(Subject, out var key) || key.IsErased)
            throw new InvalidOperationException("The key of the settings' secrets was erased.");
        var plain = Encoding.UTF8.GetBytes(value);
        var envelope = new byte[Envelope.MaxLength(plain.Length)];
        return Encoding.UTF8.GetString(envelope.AsSpan(0, Envelope.Seal(key, plain, envelope)));
    }

    private async ValueTask<string> Open(StoredSetting stored, CancellationToken cancellationToken)
    {
        var plain = new ArrayBufferWriter<byte>(64);
        var ring = _keys is null ? null : await _keys.Keys(Guid.Empty, [Subject], create: false, cancellationToken).ConfigureAwait(false);
        return ring is not null && Envelope.TryOpen(ring, Encoding.UTF8.GetBytes(stored.Value), plain)
            ? Encoding.UTF8.GetString(plain.WrittenSpan)
            : throw new InvalidOperationException($"{stored.Key} can't be opened: the key it was sealed with is gone. Enter it again.");
    }
}
