using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.Primitives;
using Tarol.Queries;
using Tarol.StronglyTypedId;

namespace Tarol.Audit;

/// <summary>
/// Feeds the change log from the event feed (TN-64, AU-1 option B): one row per event and changed field, the "before" from the last
/// value of the field, both written with the checkpoint (exactly once); an event that changed no audited field is one row without a field, so
/// every event leaves one. Every member of every event of the audited aggregates is a field (its JSON name) unless <c>[NotAudited]</c>; an
/// <c>[AuditItem]</c> member names the item of a list whose fields the event sets; a <c>[PersonalData]</c> value is kept sealed under its subject's key, so it reads as
/// <c>null</c> once the subject is erased (crypto-shredding, AU-3). A new version rebuilds the rows from the feed.
/// </summary>
public sealed class AuditHost : ProjectionHost
{
    /// <summary>The projection name: <c>tarol-audit</c>.</summary>
    public const string ProjectionName = "tarol-audit";

    /// <summary>The meter of the row counter.</summary>
    public new const string MeterName = "Tarol.Audit";

    private const string RowScope = "tarol.audit.row";

    // a value's key is its field, after the item's key for an item's: JSON holds no such character unescaped
    private const char ItemEnd = '\u001f';

    // a longer item is its hash in the key: an index entry of PostgreSQL holds 2.7 KB
    private const int LongestItem = 256;
    private static readonly Meter SharedMeter = new(MeterName);
    private readonly AuditRegistry _registry;
    private readonly IAuditStore _store;
    private readonly EventCodec _codec;
    private readonly IKeyStore? _keys;
    private readonly HashSet<string> _streamTypes;
    private readonly Counter<long> _rows;

    /// <summary>Creates the host.</summary>
    /// <param name="registry">The audited aggregates.</param>
    /// <param name="store">The log's store.</param>
    /// <param name="feed">The event feed.</param>
    /// <param name="codec">The event codec (the aggregates must be registered).</param>
    /// <param name="keys">The key store, when the application seals personal data.</param>
    /// <param name="time">The clock.</param>
    /// <param name="logger">The log.</param>
    /// <param name="signal">Wakes the host after a commit.</param>
    /// <param name="gate">Lets one process run the host.</param>
    /// <param name="meters">Creates the meters.</param>
    public AuditHost(AuditRegistry registry, IAuditStore store, IEventFeed feed, EventCodec codec, IKeyStore? keys = null, TimeProvider? time = null,
        ILogger<AuditHost>? logger = null, IFeedSignal? signal = null, IProjectionGate? gate = null, IMeterFactory? meters = null)
        : base(ProjectionName, NotNull(registry).Version, feed, registry.Projection, time, logger, signal, gate, meters)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(codec);
        _registry = registry;
        _store = store;
        _codec = codec;
        _keys = keys;
        _streamTypes = new HashSet<string>(registry.StreamTypes, StringComparer.Ordinal);
        _rows = (meters?.Create(MeterName) ?? SharedMeter).CreateCounter<long>("tarol.audit.rows", "{row}", "Change log rows written from the feed.");
    }

    /// <summary>The log's store.</summary>
    public IAuditStore Store => _store;

    /// <summary>The projection version the log reads.</summary>
    public int LogVersion => _registry.Version;

    private static AuditRegistry NotNull(AuditRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return registry;
    }

    /// <inheritdoc />
    protected override ValueTask Prepare(CancellationToken cancellationToken) => _store.Prepare(_registry.Version, cancellationToken);

    /// <inheritdoc />
    protected override ValueTask<ProjectionCheckpoint> LoadCheckpoint(CancellationToken cancellationToken) => _store.Checkpoint(_registry.Version, cancellationToken);

    /// <inheritdoc />
    protected override async ValueTask<(bool Written, int Rows)> Write(IReadOnlyList<PositionedEvent> events, GlobalPosition from, GlobalPosition through,
        ProjectionState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        var mine = events.Where(e => _streamTypes.Contains(e.StreamType)).ToList();
        var objects = mine.Select(static e => (TenantOf(e.Event.Context), ObjectOf(e.Event))).Distinct().ToList();
        var known = objects.Count == 0
            ? new Dictionary<AuditValueKey, string?>()
            : new Dictionary<AuditValueKey, string?>(await _store.Values(_registry.Version, objects, cancellationToken).ConfigureAwait(false));
        // the objects and items an event named before, each as the key of its values without a field
        var touched = new HashSet<AuditValueKey>(known.Keys.SelectMany(static k => new[] { k with { Field = "" }, k with { Field = k.Field[..(k.Field.IndexOf(ItemEnd, StringComparison.Ordinal) + 1)] } }));
        var batch = new Collected(known, touched, new Dictionary<AuditValueKey, string?>(), [], []);
        var entries = new List<AuditEntry>();
        foreach (var e in mine)
            await Collect(e, batch, entries, cancellationToken).ConfigureAwait(false);
        var written = await _store.Write(_registry.Version, new AuditBatch(entries, batch.Values, batch.Removed, from, through, state) { RemovedValues = batch.RemovedValues }, cancellationToken)
            .ConfigureAwait(false);
        if (written && entries.Count > 0)
            _rows.Add(entries.Count);
        return (written, entries.Count);
    }

    /// <summary>What a batch knows and changes besides its rows: the values of before and of its own events, and what it forgets.</summary>
    private sealed record Collected(Dictionary<AuditValueKey, string?> Known, HashSet<AuditValueKey> Touched, Dictionary<AuditValueKey, string?> Values,
        HashSet<(Guid Tenant, Guid Target)> Removed, HashSet<AuditValueKey> RemovedValues)
    {
        public void Set(AuditValueKey key, string? value)
        {
            Known[key] = value;
            Values[key] = value;
        }

        /// <summary>The first event that names the object or item <paramref name="scope"/>; kept with the values, so a later batch knows.</summary>
        public bool Touch(AuditValueKey scope)
        {
            if (!Touched.Add(scope))
                return false;
            Set(scope, null);
            return true;
        }

        /// <summary>Forgets the object, or only the item.</summary>
        public void Forget(AuditValueKey scope)
        {
            foreach (var key in Known.Keys.Where(k => k.Tenant == scope.Tenant && k.Target == scope.Target && k.Field.StartsWith(scope.Field, StringComparison.Ordinal)).ToList())
            {
                Known.Remove(key);
                Values.Remove(key);
                if (scope.Field.Length > 0)
                    RemovedValues.Add(key);
            }
            if (scope.Field.Length == 0)
                Removed.Add((scope.Tenant, scope.Target));
            Touched.RemoveWhere(k => k.Tenant == scope.Tenant && k.Target == scope.Target && k.Field.StartsWith(scope.Field, StringComparison.Ordinal));
        }
    }

    private async ValueTask Collect(PositionedEvent positioned, Collected batch, List<AuditEntry> entries, CancellationToken cancellationToken)
    {
        var recorded = positioned.Event;
        if (!_codec.TryDescribe(positioned.StreamType, recorded.Event.Event, out var entry) || entry.Audit is { Excluded: true })
            return;
        var tenant = TenantOf(recorded.Context);
        var obj = ObjectOf(recorded);
        var (plain, stored) = await Stored(positioned.StreamType, entry, recorded, tenant, cancellationToken).ConfigureAwait(false);
        var capture = recorded.Context.Capture;
        var row = new AuditEntry(Guid.Empty, tenant, recorded.RecordedAt, AuditKind.Changed, recorded.Context.Actor, positioned.StreamType, obj, null, null, null)
        {
            Stream = recorded.StreamId,
            Event = entry.Type.Alias,
            CapturedAt = capture?.At,
            Device = capture?.Device,
            Client = recorded.Context.Client,
        };
        using var plainDocument = JsonDocument.Parse(plain);
        var whole = new AuditValueKey(tenant, obj, "");
        var scope = whole;
        if (entry.Audit?.Item is { } member && plainDocument.RootElement.TryGetProperty(JsonName(member), out var named) && Text(named) is { } item)
        {
            row = row with { Item = named.ValueKind == JsonValueKind.String ? named.GetString() : item };
            scope = whole with { Field = (item.Length <= LongestItem ? item : "#" + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(item)))) + ItemEnd };
        }

        if (entry.Audit is { Removed: true })
        {
            entries.Add(row with { Id = RowId(positioned, "", 0), Kind = AuditKind.Removed });
            batch.Forget(scope);
            if (scope != whole)
                batch.Touch(whole);
            return;
        }

        var skip = Skipped(entry.Audit);
        var isNew = batch.Touch(whole);
        if (scope != whole)
            isNew = batch.Touch(scope);
        using var storedDocument = stored is null ? null : JsonDocument.Parse(stored);
        if (entry.Audit?.Time is { } time && plainDocument.RootElement.TryGetProperty(JsonName(time), out var device)
            && device.ValueKind == JsonValueKind.String && device.TryGetDateTimeOffset(out var at))
            row = row with { CapturedAt = at };
        var before = entries.Count;
        var place = -1;
        foreach (var property in plainDocument.RootElement.EnumerateObject())
        {
            place++;
            if (skip.Contains(property.Name))
                continue;
            var plainAfter = Text(property.Value);
            var after = storedDocument is not null && storedDocument.RootElement.TryGetProperty(property.Name, out var sealedValue)
                ? Text(sealedValue)
                : plainAfter;
            var key = scope with { Field = scope.Field + property.Name };
            var had = batch.Known.TryGetValue(key, out var last);
            // compare in plain text: a sealed value is sealed with a fresh nonce each time
            if (had && string.Equals(await Plain(last, tenant, cancellationToken).ConfigureAwait(false), plainAfter, StringComparison.Ordinal))
                continue;                                                                       // the same value: no row of its own
            if (!had && plainAfter is null && !isNew)
                continue;                                                                       // null on a field never set
            batch.Set(key, after);
            entries.Add(row with
            {
                Id = RowId(positioned, property.Name, place),
                Kind = isNew ? AuditKind.Created : AuditKind.Changed,
                Field = property.Name,
                Before = had ? last : null,
                After = after,
            });
        }
        // an event that changed no field (a lifecycle step such as Retired, or the same value again) is a fact of its own: one row with its alias
        if (entries.Count == before)
            entries.Add(row with { Id = RowId(positioned, "", 0), Kind = isNew ? AuditKind.Created : AuditKind.Changed });
    }

    // a value as the log keeps it: JSON, a string without escaping of non-ASCII letters (a person reads the log), null as null
    private static string? Text(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.String:
                var buffer = new ArrayBufferWriter<byte>();
                using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
                    writer.WriteStringValue(value.GetString());
                return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
            default:
                return value.GetRawText();
        }
    }

    // a stored value in plain text: an envelope opened with its subject's key (an erased one reads as null)
    private async ValueTask<string?> Plain(string? stored, Guid tenant, CancellationToken cancellationToken)
    {
        if (stored is null)
            return null;
        var bytes = System.Text.Encoding.UTF8.GetBytes(stored);
        if (!EventCodec.IsSealed(bytes))
            return stored;
        var subjects = new List<Guid>();
        EventCodec.SealedSubjects(bytes, subjects);
        var ring = _keys is null ? null : await _keys.Keys(tenant, subjects, create: false, cancellationToken).ConfigureAwait(false);
        var opened = new ArrayBufferWriter<byte>(bytes.Length);
        EventCodec.OpenState(bytes, ring, opened);
        var text = System.Text.Encoding.UTF8.GetString(opened.WrittenSpan);
        return text == "null" ? null : text;
    }

    // the payload plain, and as stored when it holds personal data: sealed under its subjects' keys (an erased subject's as null)
    private async ValueTask<(byte[] Plain, byte[]? Stored)> Stored(string streamType, EventCatalogEntry entry, RecordedEvent recorded, Guid tenant,
        CancellationToken cancellationToken)
    {
        var plain = new ArrayBufferWriter<byte>(256);
        var type = _codec.Encode(streamType, recorded.Event.Event, plain);
        var bytes = plain.WrittenSpan.ToArray();
        if (entry.Personal is null || _keys is null)
            return (bytes, null);
        var subjects = new List<Guid>();
        _codec.SubjectsOf(streamType, type, bytes, recorded.StreamId, subjects);
        if (subjects.Count == 0)
            return (bytes, null);
        var ring = await _keys.Keys(tenant, [.. subjects.Distinct()], create: false, cancellationToken).ConfigureAwait(false);
        var sealedPayload = new ArrayBufferWriter<byte>(bytes.Length + 128);
        return _codec.SealStored(streamType, type, bytes, recorded.StreamId, ring, sealedPayload) ? (bytes, sealedPayload.WrittenSpan.ToArray()) : (bytes, null);
    }

    private HashSet<string> Skipped(EventAudit? audit)
    {
        var skip = new HashSet<string>(StringComparer.Ordinal);
        if (audit is null)
            return skip;
        foreach (var member in audit.NotAudited)
            skip.Add(JsonName(member));
        if (audit.Item is { } item)
            skip.Add(JsonName(item));                                                           // the row's, not a field
        if (audit.Time is { } time)
            skip.Add(JsonName(time));                                                           // the device time is the row's, not a field
        return skip;
    }

    private string JsonName(AuditMember member) => member.JsonName ?? _codec.Options.PropertyNamingPolicy?.ConvertName(member.Name) ?? member.Name;

    // The log is read by (at, id), newest first, and the events of one commit have one time. So the id starts with the event's place in the
    // store (48 bits) and, counted down, the field's place in the event (12 bits): a later event comes first, its fields in their order.
    // The rest stays the hash, so a rebuild writes the same id.
    private static Guid RowId(PositionedEvent e, string field, int place)
    {
        Span<byte> id = stackalloc byte[16];
        Id<AuditEntry>.Derive(RowScope, e.Event.EventId, field).Value.TryWriteBytes(id, bigEndian: true, out _);
        BinaryPrimitives.WriteUInt64BigEndian(id, ((ulong)e.Position.Position << 16) | 0x8000 | (uint)(0xFFF - Math.Min(place, 0xFFF)));
        return new Guid(id, bigEndian: true);
    }

    internal static Guid TenantOf(OperationContext context) => context.Tenant.TryGetValue(out Id<ITenant> tenant) ? tenant.Value : Guid.Empty;

    private static Guid ObjectOf(RecordedEvent recorded) => recorded.Event.EntityId == Guid.Empty ? recorded.StreamId : recorded.Event.EntityId;
}
