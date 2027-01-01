using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Tarol.Primitives;

namespace Tarol.Persistence;

/// <summary>
/// Turns an aggregate's events into stored (alias, version, JSON payload) and back, from the generated
/// <c>T.EventTypes</c> catalog and the JSON options of your <c>JsonSerializerContext</c>. No reflection: payloads go
/// through the options' source-generated metadata, so list every event with <c>[JsonSerializable]</c>. When events hold value
/// objects of the context's own assembly, make the context metadata-only
/// (<c>[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]</c>, TVAL011) and put
/// <c>ValueObjectJson.Resolver</c> first (<c>ValueObjectJson.Options(AppJson.Default)</c>). With the default mode the context's
/// serialization fast path writes such a value object as <c>{"value":…}</c> past the resolver, and the codec cannot read it back.
/// <code>
/// var codec = new EventCodec(ValueObjectJson.Options(AppJson.Default))
///     .Add&lt;Auction&gt;()                      // throws now if an event has no JSON metadata
///     .Upcast&lt;Auction&gt;(new OpenedV1ToV2());
/// </code>
/// </summary>
/// <remarks>
/// Register every aggregate before the codec is used; registration is thread-safe, reads take no lock. A stored alias or
/// version that the aggregate no longer has and that no upcaster moves throws <see cref="InvalidOperationException"/>:
/// events are the truth, a store never skips one.
/// </remarks>
public sealed class EventCodec
{
    private readonly Lock _gate = new();
    private volatile Tables _tables = new([], [], [], [], [], [], [], [], []);

    /// <summary>Creates a codec over <paramref name="options"/> (made read-only).</summary>
    /// <param name="options">
    /// The JSON options of the payloads, with <c>ValueObjectJson.Resolver</c> first and a metadata-only context when events hold value
    /// objects of the context's assembly.
    /// </param>
    public EventCodec(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.MakeReadOnly(); // throws when the options have no resolver: pass your context's options
        Options = options;
    }

    /// <summary>The payload options (also fit for the stored state of the same aggregates).</summary>
    public JsonSerializerOptions Options { get; }

    /// <summary>Registers <typeparamref name="T"/>'s events.</summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <returns>This codec.</returns>
    /// <exception cref="InvalidOperationException">An event has no JSON metadata in <see cref="Options"/>, or another aggregate has the same stream type.</exception>
    public EventCodec Add<T>()
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        var catalog = T.EventTypes;
        var missing = catalog.Events.Where(e => !Options.TryGetTypeInfo(e.ClrType, out _)).Select(static e => e.ClrType.Name).ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException(
                $"The JSON options of the event codec have no metadata for {string.Join(", ", missing)} ({typeof(T).Name}): add [JsonSerializable(typeof(…))] for each to your JsonSerializerContext.");
        lock (_gate)
        {
            var t = _tables;
            if (t.StreamTypes.TryGetValue(typeof(T), out _))
                return this;
            if (t.Streams.ContainsKey(catalog.StreamType))
                throw new InvalidOperationException($"Stream type '{catalog.StreamType}' of {typeof(T).Name} is registered for another aggregate; pin a unique one with [StreamType].");
            var current = new Dictionary<(string, string), JsonTypeInfo>(t.Current);
            var entries = new Dictionary<(string, Type), EventCatalogEntry>(t.Entries);
            var personal = new Dictionary<(string, string), ResolvedShape>(t.Personal);
            foreach (var e in catalog.Events)
            {
                current[(catalog.StreamType, Key(e.Type))] = Options.GetTypeInfo(e.ClrType);
                entries[(catalog.StreamType, e.ClrType)] = e;
                if (e.Personal is { } shape)
                    personal[(catalog.StreamType, Key(e.Type))] = ResolvedShape.From(shape, Options.PropertyNamingPolicy);
            }

            var states = new Dictionary<string, ResolvedShape>(t.States);
            if (catalog.State is { } state)
                states[catalog.StreamType] = ResolvedShape.From(state, naming: null); // state names are fixed by the generator
            _tables = t with
            {
                Streams = new Dictionary<string, Type>(t.Streams) { [catalog.StreamType] = typeof(T) },
                StreamTypes = new Dictionary<Type, string>(t.StreamTypes) { [typeof(T)] = catalog.StreamType },
                Current = current,
                Entries = entries,
                Personal = personal,
                Schemas = new Dictionary<string, int>(t.Schemas) { [catalog.StreamType] = T.StateSchema },
                States = states,
                Retention = catalog.RetentionDays is { } days ? new Dictionary<string, int>(t.Retention) { [catalog.StreamType] = days } : t.Retention,
            };
        }
        return this;
    }

    /// <summary>
    /// The catalog entry of an event of a registered stream type (TN-64): its stored type, personal shape and audit marks, for
    /// consumers of the feed that know the stream type but not the aggregate type (the audit).
    /// </summary>
    /// <param name="streamType">The stream type.</param>
    /// <param name="domainEvent">The event.</param>
    /// <param name="entry">The entry.</param>
    /// <returns>Whether the event belongs to a registered stream type.</returns>
    public bool TryDescribe(string streamType, DomainEvent domainEvent, out EventCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(streamType);
        ArgumentNullException.ThrowIfNull(domainEvent);
        return _tables.Entries.TryGetValue((streamType, domainEvent.GetType()), out entry);
    }

    /// <summary>Writes an event of a registered stream type as it is stored, unsealed (TN-64; the non-generic <see cref="Encode{T}(DomainEvent, IBufferWriter{byte})"/>).</summary>
    /// <param name="streamType">The stream type.</param>
    /// <param name="domainEvent">The event.</param>
    /// <param name="payload">Receives the UTF-8 JSON.</param>
    /// <returns>The stored event type.</returns>
    /// <exception cref="InvalidOperationException">The event is not one of <paramref name="streamType"/>.</exception>
    public EventType Encode(string streamType, DomainEvent domainEvent, IBufferWriter<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!TryDescribe(streamType, domainEvent, out var entry) || !_tables.Current.TryGetValue((streamType, Key(entry.Type)), out var info))
            throw new InvalidOperationException($"{domainEvent.GetType().Name} is not an event of '{streamType}'.");
        using var writer = new Utf8JsonWriter(payload);
        JsonSerializer.Serialize(writer, domainEvent, info);
        return entry.Type;
    }

    /// <summary>The subjects an event's personal members are sealed under (TN-64; the non-generic <c>SubjectsOf&lt;T&gt;</c>).</summary>
    /// <param name="streamType">The stream type.</param>
    /// <param name="type">The stored event type.</param>
    /// <param name="payload">The unsealed payload.</param>
    /// <param name="stream">The stream id (the subject of members without their own).</param>
    /// <param name="subjects">Receives the subjects.</param>
    public void SubjectsOf(string streamType, EventType type, ReadOnlySpan<byte> payload, Guid stream, ICollection<Guid> subjects)
    {
        ArgumentNullException.ThrowIfNull(subjects);
        if (_tables.Personal.TryGetValue((streamType, Key(type)), out var shape))
            PersonalJson.Subjects(shape, payload, stream, subjects);
    }

    /// <summary>
    /// Seals the personal members of a payload as they are stored, an erased subject's as <see langword="null"/> (TN-64; the non-generic
    /// <c>SealStored&lt;T&gt;</c>, for a store that keeps values beside the event store).
    /// </summary>
    /// <param name="streamType">The stream type.</param>
    /// <param name="type">The stored event type.</param>
    /// <param name="payload">The unsealed payload.</param>
    /// <param name="stream">The stream id.</param>
    /// <param name="keys">The subjects' keys.</param>
    /// <param name="sealedPayload">Receives the sealed payload.</param>
    /// <returns>Whether the event has personal members (else nothing is written).</returns>
    public bool SealStored(string streamType, EventType type, ReadOnlySpan<byte> payload, Guid stream, KeyRing keys, IBufferWriter<byte> sealedPayload)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(sealedPayload);
        if (!_tables.Personal.TryGetValue((streamType, Key(type)), out var shape))
            return false;
        PersonalJson.Seal(shape, payload, stream, keys, sealedPayload, nullErased: true);
        return true;
    }

    /// <summary>Registers an upcaster for a stored (alias, version) of <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The aggregate type (registered with <see cref="Add{T}"/>).</typeparam>
    /// <param name="upcaster">The upcaster.</param>
    /// <returns>This codec.</returns>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> is not registered, or an upcaster for the same <see cref="IEventUpcaster.From"/> exists.</exception>
    public EventCodec Upcast<T>(IEventUpcaster upcaster)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentNullException.ThrowIfNull(upcaster);
        if (upcaster.From == upcaster.Into)
            throw new ArgumentException($"The upcaster {upcaster.GetType().Name} does not move '{upcaster.From.Alias}' v{upcaster.From.Version}.", nameof(upcaster));
        var streamType = StreamTypeOf<T>();
        lock (_gate)
        {
            var t = _tables;
            var key = (streamType, Key(upcaster.From));
            if (t.Upcasters.ContainsKey(key))
                throw new InvalidOperationException($"An upcaster for '{upcaster.From.Alias}' v{upcaster.From.Version} of {typeof(T).Name} is already registered.");
            _tables = t with { Upcasters = new Dictionary<(string, string), IEventUpcaster>(t.Upcasters) { [key] = upcaster } };
        }
        return this;
    }

    /// <summary>Whether <typeparamref name="T"/> is registered.</summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <returns><see langword="true"/> after <see cref="Add{T}"/>.</returns>
    public bool IsRegistered<T>()
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => _tables.StreamTypes.ContainsKey(typeof(T));

    /// <summary>The stream type of a registered aggregate.</summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <returns>Its stream type.</returns>
    /// <exception cref="InvalidOperationException"><typeparamref name="T"/> is not registered.</exception>
    public string StreamTypeOf<T>()
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => _tables.StreamTypes.TryGetValue(typeof(T), out var streamType) ? streamType
            : throw new InvalidOperationException($"{typeof(T).Name} is not registered with the event codec: call Add<{typeof(T).Name}>().");

    /// <summary>Writes <paramref name="domainEvent"/>'s payload as UTF-8 JSON.</summary>
    /// <typeparam name="T">The aggregate the event belongs to (registered).</typeparam>
    /// <param name="domainEvent">The event.</param>
    /// <param name="payload">Where the JSON goes.</param>
    /// <returns>The stored alias and version.</returns>
    public EventType Encode<T>(DomainEvent domainEvent, IBufferWriter<byte> payload)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        ArgumentNullException.ThrowIfNull(payload);
        var type = T.EventTypeOf(domainEvent);
        if (!_tables.Current.TryGetValue((StreamTypeOf<T>(), Key(type)), out var info))
            throw new InvalidOperationException($"{domainEvent.GetType().Name} is not an event of {typeof(T).Name}.");
        using var writer = new Utf8JsonWriter(payload);
        JsonSerializer.Serialize(writer, domainEvent, info);
        return type;
    }

    /// <summary>The <c>[Retention(Days)]</c> of the registered aggregates, by stream type (DP-7).</summary>
    public IReadOnlyDictionary<string, int> RetentionDays => _tables.Retention;

    /// <summary>
    /// The <see cref="IAggregateRoot{TSelf}.StateSchema"/> of the registered aggregates, by stream type; 0 = no stored state. Who reads the
    /// table <c>streams</c> itself compares it with the column <c>schema</c>: a state of another schema is not what a load returns.
    /// </summary>
    public IReadOnlyDictionary<string, int> StateSchemas => _tables.Schemas;

    /// <summary>The registered stream types.</summary>
    public IReadOnlyCollection<string> StreamTypes => _tables.Streams.Keys;

    /// <summary>Whether a registered aggregate has <c>[PersonalData]</c> in an event or its state (it is sealed and needs keys).</summary>
    /// <typeparam name="T">The aggregate type.</typeparam>
    /// <returns><see langword="true"/> when anything of it is sealed.</returns>
    public bool HasPersonalData<T>()
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => HasPersonalData(StreamTypeOf<T>());

    /// <summary>Whether a registered stream type has <c>[PersonalData]</c> in an event or its state.</summary>
    /// <param name="streamType">The stream type.</param>
    /// <returns><see langword="true"/> when anything of it is sealed.</returns>
    public bool HasPersonalData(string streamType)
    {
        var t = _tables;
        return t.States.ContainsKey(streamType) || t.Personal.Keys.Any(k => k.Item1 == streamType);
    }

    /// <summary>The subjects whose keys sealing a payload needs (DP-2): the stream id or the <c>Subject</c> member of each non-null personal field.</summary>
    /// <typeparam name="T">The aggregate type (registered).</typeparam>
    /// <param name="type">The event's stored type (what <see cref="Encode{T}(DomainEvent, IBufferWriter{byte})"/> returned).</param>
    /// <param name="payload">The plain payload.</param>
    /// <param name="stream">The stream id.</param>
    /// <param name="subjects">Receives the subjects (each once).</param>
    public void SubjectsOf<T>(EventType type, ReadOnlySpan<byte> payload, Guid stream, ICollection<Guid> subjects)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentNullException.ThrowIfNull(subjects);
        if (_tables.Personal.TryGetValue((StreamTypeOf<T>(), Key(type)), out var shape))
            PersonalJson.Subjects(shape, payload, stream, subjects);
    }

    /// <summary>The subjects of an event's personal fields (encodes it once; a store prefers the payload overload).</summary>
    /// <typeparam name="T">The aggregate type (registered).</typeparam>
    /// <param name="domainEvent">The event.</param>
    /// <param name="stream">The stream id.</param>
    /// <returns>The subjects; empty when the event has no personal data.</returns>
    public IReadOnlyList<Guid> SubjectsOf<T>(DomainEvent domainEvent, Guid stream)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        var type = Encode<T>(domainEvent, buffer);
        var subjects = new List<Guid>();
        SubjectsOf<T>(type, buffer.WrittenSpan, stream, subjects);
        return subjects;
    }

    /// <summary>Seals the personal fields of a plain payload (DP-2: after the serializer).</summary>
    /// <typeparam name="T">The aggregate type (registered).</typeparam>
    /// <param name="type">The event's stored type.</param>
    /// <param name="payload">The plain payload.</param>
    /// <param name="stream">The stream id.</param>
    /// <param name="keys">The keys of every subject <see cref="SubjectsOf{T}(EventType, ReadOnlySpan{byte}, Guid, ICollection{Guid})"/> returned.</param>
    /// <param name="sealedPayload">Receives the sealed payload; nothing is written when the event has no personal data.</param>
    /// <returns><see langword="false"/> when the event has no personal data: store <paramref name="payload"/> as it is.</returns>
    /// <exception cref="SubjectErasedException">A subject is erased (a store returns <see cref="DataProtectionErrors.SubjectErased"/>).</exception>
    public bool Seal<T>(EventType type, ReadOnlySpan<byte> payload, Guid stream, KeyRing keys, IBufferWriter<byte> sealedPayload)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(sealedPayload);
        if (!_tables.Personal.TryGetValue((StreamTypeOf<T>(), Key(type)), out var shape))
            return false;
        PersonalJson.Seal(shape, payload, stream, keys, sealedPayload);
        return true;
    }

    /// <summary>
    /// Seals the personal fields of a payload stored before they were marked (a history rewrite, e.g.
    /// <c>NpgsqlAggregateStore.SealHistory</c>): like <see cref="Seal{T}"/>, but a field of an erased subject is written as
    /// <c>null</c>, because the erasure could not reach the plaintext.
    /// </summary>
    /// <typeparam name="T">The aggregate type (registered).</typeparam>
    /// <param name="type">The event's stored type.</param>
    /// <param name="payload">The stored, plain payload (a field that is sealed already would be sealed again).</param>
    /// <param name="stream">The stream id.</param>
    /// <param name="keys">The keys of its subjects.</param>
    /// <param name="sealedPayload">Receives the sealed payload.</param>
    /// <returns><see langword="false"/> when the event has no personal data.</returns>
    public bool SealStored<T>(EventType type, ReadOnlySpan<byte> payload, Guid stream, KeyRing keys, IBufferWriter<byte> sealedPayload)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(sealedPayload);
        if (!_tables.Personal.TryGetValue((StreamTypeOf<T>(), Key(type)), out var shape))
            return false;
        PersonalJson.Seal(shape, payload, stream, keys, sealedPayload, nullErased: true);
        return true;
    }

    /// <summary>The aliases and versions of <typeparamref name="T"/>'s events that hold personal data.</summary>
    /// <typeparam name="T">The aggregate type (registered).</typeparam>
    /// <returns>The stored types.</returns>
    public static IReadOnlyList<EventType> PersonalEventTypes<T>()
        where T : AggregateRoot<T>, IAggregateRoot<T>
        => [.. T.EventTypes.Events.Where(static e => e.Personal is not null).Select(static e => e.Type)];

    /// <summary>Writes an event's payload with its personal fields sealed.</summary>
    /// <typeparam name="T">The aggregate the event belongs to (registered).</typeparam>
    /// <param name="domainEvent">The event.</param>
    /// <param name="payload">Where the JSON goes.</param>
    /// <param name="stream">The stream id.</param>
    /// <param name="keys">The keys of the event's subjects.</param>
    /// <returns>The stored alias and version.</returns>
    /// <exception cref="SubjectErasedException">A subject is erased.</exception>
    public EventType Encode<T>(DomainEvent domainEvent, IBufferWriter<byte> payload, Guid stream, KeyRing keys)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(keys);
        var plain = new ArrayBufferWriter<byte>(256);
        var type = Encode<T>(domainEvent, plain);
        if (!Seal<T>(type, plain.WrittenSpan, stream, keys, payload))
        {
            plain.WrittenSpan.CopyTo(payload.GetSpan(plain.WrittenCount));
            payload.Advance(plain.WrittenCount);
        }

        return type;
    }

    /// <summary>The subjects of every sealed field in a stored payload or state (the keys opening it needs).</summary>
    /// <param name="stored">The stored JSON.</param>
    /// <param name="subjects">Receives the subjects (each once).</param>
    public static void SealedSubjects(ReadOnlySpan<byte> stored, ICollection<Guid> subjects)
    {
        ArgumentNullException.ThrowIfNull(subjects);
        if (PersonalJson.HasEnvelope(stored))
            PersonalJson.SealedSubjects(stored, subjects);
    }

    /// <summary>
    /// Whether stored JSON may hold a sealed field (a cheap byte search, no parse). Text from a user can look sealed too; what
    /// a store sealed is what it recorded (<c>sealedSubjects</c> of <see cref="Decode(string, EventType, ReadOnlySpan{byte}, KeyRing, IReadOnlyCollection{Guid})"/>).
    /// </summary>
    /// <param name="stored">The stored JSON.</param>
    /// <returns><see langword="false"/> when it holds none.</returns>
    public static bool IsSealed(ReadOnlySpan<byte> stored) => PersonalJson.HasEnvelope(stored);

    /// <summary>Reads a stored event, opening its sealed fields with <paramref name="keys"/> before the upcasters (DP-2).</summary>
    /// <param name="streamType">The stream type it was stored under.</param>
    /// <param name="stored">Its stored alias and version.</param>
    /// <param name="payload">Its stored payload.</param>
    /// <param name="keys">The keys of its <see cref="SealedSubjects"/>; an erased subject's fields read as <c>null</c>.</param>
    /// <returns>The event.</returns>
    /// <exception cref="System.Security.Cryptography.CryptographicException">A sealed <c>[PersonalData]</c> member was tampered with or relabelled.</exception>
    /// <remarks>A store that records the sealed subjects passes them (the overload with <c>sealedSubjects</c>): a user can write text that looks sealed.</remarks>
    public DomainEvent Decode(string streamType, EventType stored, ReadOnlySpan<byte> payload, KeyRing keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return DecodeOpened(streamType, stored, payload, keys, null);
    }

    /// <summary>
    /// Reads a stored event as a store does: only a field sealed for one of <paramref name="sealedSubjects"/> is opened. Text
    /// that only looks like a sealed field stays text. An erased subject's <c>[PersonalData]</c> members read as <c>null</c>.
    /// </summary>
    /// <param name="streamType">The stream type it was stored under.</param>
    /// <param name="stored">Its stored alias and version.</param>
    /// <param name="payload">Its stored payload.</param>
    /// <param name="keys">The keys of <paramref name="sealedSubjects"/>; <see langword="null"/> = as if every subject were erased.</param>
    /// <param name="sealedSubjects">What the store recorded beside the payload when it sealed it (<see cref="SubjectsOf{T}(EventType, ReadOnlySpan{byte}, Guid, ICollection{Guid})"/>); empty = nothing is sealed.</param>
    /// <returns>The event.</returns>
    /// <exception cref="System.Security.Cryptography.CryptographicException">A sealed <c>[PersonalData]</c> member was tampered with or relabelled.</exception>
    public DomainEvent Decode(string streamType, EventType stored, ReadOnlySpan<byte> payload, KeyRing? keys, IReadOnlyCollection<Guid> sealedSubjects)
    {
        ArgumentNullException.ThrowIfNull(sealedSubjects);
        return DecodeOpened(streamType, stored, payload, keys, sealedSubjects);
    }

    /// <summary>The subjects of an aggregate's plain stored state (what <see cref="SealState{T}"/> needs).</summary>
    /// <typeparam name="T">The aggregate type (registered).</typeparam>
    /// <param name="state">The plain state (<c>T.WriteState</c>).</param>
    /// <param name="stream">The stream id.</param>
    /// <param name="subjects">Receives the subjects.</param>
    public void StateSubjectsOf<T>(ReadOnlySpan<byte> state, Guid stream, ICollection<Guid> subjects)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentNullException.ThrowIfNull(subjects);
        if (_tables.States.TryGetValue(StreamTypeOf<T>(), out var shape))
            PersonalJson.Subjects(shape, state, stream, subjects);
    }

    /// <summary>Seals the personal members of an aggregate's stored state (and of its entities).</summary>
    /// <typeparam name="T">The aggregate type (registered).</typeparam>
    /// <param name="state">The plain state.</param>
    /// <param name="stream">The stream id.</param>
    /// <param name="keys">The keys of its subjects.</param>
    /// <param name="sealedState">Receives the sealed state; nothing is written when the state has no personal members.</param>
    /// <returns><see langword="false"/> when the state has no personal members: store <paramref name="state"/> as it is.</returns>
    /// <exception cref="SubjectErasedException">A subject is erased.</exception>
    public bool SealState<T>(ReadOnlySpan<byte> state, Guid stream, KeyRing keys, IBufferWriter<byte> sealedState)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(sealedState);
        if (!_tables.States.TryGetValue(StreamTypeOf<T>(), out var shape))
            return false;
        PersonalJson.Seal(shape, state, stream, keys, sealedState);
        return true;
    }

    /// <summary>
    /// Opens the sealed fields of stored JSON (a value, a state or a payload); erased subjects' fields read as <c>null</c>. A
    /// string that no key opens stays as it is: nothing says here which members are personal.
    /// </summary>
    /// <param name="stored">The stored JSON.</param>
    /// <param name="keys">The keys of its <see cref="SealedSubjects"/>; <see langword="null"/> = every sealed field reads as <c>null</c>.</param>
    /// <param name="opened">Receives the opened JSON; nothing is written when nothing is sealed.</param>
    /// <returns><see langword="false"/> when nothing is sealed: read <paramref name="stored"/> as it is.</returns>
    public static bool OpenState(ReadOnlySpan<byte> stored, KeyRing? keys, IBufferWriter<byte> opened)
    {
        ArgumentNullException.ThrowIfNull(opened);
        if (!PersonalJson.HasEnvelope(stored))
            return false;
        PersonalJson.Open(stored, keys, opened);
        return true;
    }

    /// <summary>
    /// Opens a stored state as a store does: only a field sealed for one of <paramref name="sealedSubjects"/> is opened. Text
    /// that only looks like a sealed field stays text. An erased subject's <c>[PersonalData]</c> members read as <c>null</c>.
    /// </summary>
    /// <param name="streamType">The stream type (registered).</param>
    /// <param name="stored">The stored state.</param>
    /// <param name="keys">The keys of <paramref name="sealedSubjects"/>; <see langword="null"/> = as if every subject were erased.</param>
    /// <param name="sealedSubjects">What the store recorded beside the state when it sealed it (<see cref="StateSubjectsOf{T}"/>); empty = nothing is sealed.</param>
    /// <param name="opened">Receives the opened JSON; nothing is written when nothing is sealed.</param>
    /// <returns><see langword="false"/> when nothing is sealed: read <paramref name="stored"/> as it is.</returns>
    /// <exception cref="System.Security.Cryptography.CryptographicException">A sealed <c>[PersonalData]</c> member was tampered with or relabelled.</exception>
    public bool OpenState(string streamType, ReadOnlySpan<byte> stored, KeyRing? keys, IReadOnlyCollection<Guid> sealedSubjects, IBufferWriter<byte> opened)
    {
        ArgumentNullException.ThrowIfNull(streamType);
        ArgumentNullException.ThrowIfNull(sealedSubjects);
        ArgumentNullException.ThrowIfNull(opened);
        if (sealedSubjects.Count == 0 || !PersonalJson.HasEnvelope(stored))
            return false;
        PersonalJson.Open(stored, keys, opened, sealedSubjects, _tables.States.GetValueOrDefault(streamType));
        return true;
    }

    /// <summary>Reads a stored event, upcasting an old payload first.</summary>
    /// <param name="streamType">The stream type it was stored under.</param>
    /// <param name="stored">Its stored alias and version.</param>
    /// <param name="payload">Its UTF-8 JSON payload.</param>
    /// <returns>The event.</returns>
    /// <exception cref="InvalidOperationException">The stream type is not registered, or no event and no upcaster match the alias and version.</exception>
    /// <exception cref="JsonException">The payload is malformed.</exception>
    /// <remarks>A sealed field reads as <c>null</c> here; pass a <see cref="KeyRing"/> to open it.</remarks>
    public DomainEvent Decode(string streamType, EventType stored, ReadOnlySpan<byte> payload) => DecodeOpened(streamType, stored, payload, null, null);

    private DomainEvent DecodeOpened(string streamType, EventType stored, ReadOnlySpan<byte> payload, KeyRing? keys, IReadOnlyCollection<Guid>? sealedSubjects)
    {
        if (sealedSubjects is { Count: 0 } || !PersonalJson.HasEnvelope(payload))
            return DecodePlain(streamType, stored, payload);
        ArgumentNullException.ThrowIfNull(streamType);
        // an old version has no shape: its sealed fields are opened wherever they are, before the upcasters
        var shape = _tables.Personal.GetValueOrDefault((streamType, Key(stored)));
        var opened = new ArrayBufferWriter<byte>(payload.Length);
        var kept = PersonalJson.Open(payload, keys, opened, sealedSubjects, shape);
        try
        {
            return DecodePlain(streamType, stored, opened.WrittenSpan);
        }
        catch (JsonException) when (kept)
        {
            // a member that is not text, sealed before its mark was removed: null after the erasure, as while it was marked
            opened.ResetWrittenCount();
            PersonalJson.Open(payload, keys, opened, sealedSubjects);
            return DecodePlain(streamType, stored, opened.WrittenSpan);
        }
    }

    private DomainEvent DecodePlain(string streamType, EventType stored, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(streamType);
        var t = _tables;
        if (!t.Streams.ContainsKey(streamType))
            throw new InvalidOperationException($"Stream type '{streamType}' is not registered with the event codec.");
        if (t.Current.TryGetValue((streamType, Key(stored)), out var info))
            return (DomainEvent)JsonSerializer.Deserialize(payload, info)!;

        var node = JsonNode.Parse(payload) as JsonObject ?? throw new JsonException($"The payload of '{stored.Alias}' v{stored.Version} is not a JSON object.");
        var type = stored;
        for (var steps = 0; steps <= t.Upcasters.Count; steps++)
        {
            if (!t.Upcasters.TryGetValue((streamType, Key(type)), out var upcaster))
                break;
            upcaster.Upcast(node);
            type = upcaster.Into;
            if (t.Current.TryGetValue((streamType, Key(type)), out info))
                return (DomainEvent)JsonSerializer.Deserialize(node, info)!;
        }
        throw new InvalidOperationException(
            $"No event of '{streamType}' is stored as '{stored.Alias}' v{stored.Version} and no upcaster moves it: pin the old alias with [EventType] or register an IEventUpcaster.");
    }

    private static string Key(EventType type) => string.Concat(type.Alias, "@", type.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private sealed record Tables(
        Dictionary<string, Type> Streams,
        Dictionary<Type, string> StreamTypes,
        Dictionary<(string, string), JsonTypeInfo> Current,
        Dictionary<(string, string), IEventUpcaster> Upcasters,
        Dictionary<(string, string), ResolvedShape> Personal,
        Dictionary<string, ResolvedShape> States,
        Dictionary<string, int> Retention,
        Dictionary<(string, Type), EventCatalogEntry> Entries,
        Dictionary<string, int> Schemas);
}
