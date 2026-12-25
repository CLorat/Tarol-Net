using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Primitives;
using Tarol.StronglyTypedId;

namespace Tarol.Persistence.Npgsql;

/// <summary>The columns of a recorded event and how they are read: raw first, then decoded per page with the keys it needs.</summary>
internal static class RecordedEvents
{
    public static string Columns(string alias) =>
        $"{alias}.tx_id::text AS tx_text, {alias}.position, {alias}.type, {alias}.stream_id, {alias}.version, {alias}.entity_id, {alias}.parent_id, "
        + $"{alias}.alias, {alias}.alias_version, {alias}.payload, {alias}.event_id, {alias}.recorded_at, {alias}.actor_kind, {alias}.actor_id, "
        + $"{alias}.on_behalf_of, {alias}.correlation_id, {alias}.causation_id, {alias}.tenant, {alias}.device, {alias}.captured_at, {alias}.subjects, {alias}.client";

    /// <summary>A recorded event as read, its payload still stored (sealed fields sealed); <c>Subjects</c>: for whom, empty when nothing is sealed.</summary>
    public sealed record Raw(GlobalPosition Position, string StreamType, Guid Tenant, Guid StreamId, long Version, Guid EntityId, Guid ParentId,
        EventType Type, byte[] Payload, Guid EventId, DateTimeOffset RecordedAt, OperationContext Context, Guid[] Subjects);

    public static Raw ReadRaw(NpgsqlDataReader reader, int offset)
    {
        var tenant = reader.GetGuid(offset + 17);
        var actor = new Actor(Enum.Parse<ActorKind>(reader.GetString(offset + 12)), reader.GetString(offset + 13),
            reader.IsDBNull(offset + 14) ? Option.None : reader.GetString(offset + 14));
        var context = new OperationContext(actor, tenant == Guid.Empty ? Option.None : (Id<ITenant>)tenant,
            (Id<ICorrelation>)reader.GetGuid(offset + 15), reader.IsDBNull(offset + 16) ? Option.None : (Id<ICausation>)reader.GetGuid(offset + 16))
        {
            // TN-60b: the capture of an offline device, when the commit had one
            Capture = reader.IsDBNull(offset + 18) && reader.IsDBNull(offset + 19) ? null
                : new Capture(reader.IsDBNull(offset + 18) ? null : reader.GetString(offset + 18),
                    reader.IsDBNull(offset + 19) ? null : reader.GetFieldValue<DateTimeOffset>(offset + 19)),
            Client = reader.IsDBNull(offset + 21) ? null : reader.GetString(offset + 21),
        };
        return new Raw(
            new GlobalPosition(ulong.Parse(reader.GetString(offset), CultureInfo.InvariantCulture), reader.GetInt64(offset + 1)),
            reader.GetString(offset + 2), tenant, reader.GetGuid(offset + 3), reader.GetInt64(offset + 4), reader.GetGuid(offset + 5),
            reader.IsDBNull(offset + 6) ? Guid.Empty : reader.GetGuid(offset + 6),
            new EventType(reader.GetString(offset + 7), reader.GetInt32(offset + 8)), reader.GetFieldValue<byte[]>(offset + 9),
            reader.GetGuid(offset + 10), reader.GetFieldValue<DateTimeOffset>(offset + 11), context, ReadSubjects(reader, offset + 20));
    }

    /// <summary>
    /// A <c>subjects</c> column: for whom the store sealed fields of the row. It, not the text of the JSON, says whether the
    /// row holds sealed fields: a user can write text that looks sealed.
    /// </summary>
    public static Guid[] ReadSubjects(NpgsqlDataReader reader, int column) => reader.IsDBNull(column) ? [] : reader.GetFieldValue<Guid[]>(column);

    /// <summary>Decodes a page: the keys of its sealed fields are fetched once per tenant (cache first).</summary>
    public static async ValueTask<PositionedEvent[]> Decode(IReadOnlyList<Raw> rows, EventCodec codec, IKeyStore? keys, CancellationToken cancellationToken)
    {
        var rings = await Rings(rows.Select(static r => (r.Tenant, r.Subjects)), keys, cancellationToken).ConfigureAwait(false);
        var events = new PositionedEvent[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var domainEvent = codec.Decode(row.StreamType, row.Type, row.Payload, rings.GetValueOrDefault(row.Tenant), row.Subjects);
            events[i] = new PositionedEvent(row.Position, row.StreamType,
                new RecordedEvent(row.StreamId, new StreamEvent(row.Version, row.EntityId, row.ParentId, domainEvent), row.EventId, row.RecordedAt, row.Context));
        }

        return events;
    }

    /// <summary>Whether an error is about the event's stored data; a missing master key is about this process.</summary>
    public static bool IsUnreadable(Exception error) => error is JsonException or (CryptographicException and not MasterKeyException);

    /// <summary>Decodes a page row by row after it failed as a whole: the rows that cannot be decoded go to <paramref name="unreadable"/>.</summary>
    public static async ValueTask<IReadOnlyList<PositionedEvent>> Decode(IReadOnlyList<Raw> rows, ICollection<UnreadableEvent> unreadable, EventCodec codec, IKeyStore? keys,
        CancellationToken cancellationToken)
    {
        var events = new List<PositionedEvent>(rows.Count);
        foreach (var row in rows)
        {
            try
            {
                events.AddRange(await Decode([row], codec, keys, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception e) when (IsUnreadable(e))
            {
                unreadable.Add(new UnreadableEvent(row.Position, new StreamRef(row.Tenant, row.StreamType, row.StreamId), row.EventId, e));
            }
        }
        return events;
    }

    /// <summary>One key ring per tenant for the <paramref name="sealedRows"/>; empty without a key store.</summary>
    public static async ValueTask<Dictionary<Guid, KeyRing>> Rings(IEnumerable<(Guid Tenant, Guid[] Subjects)> sealedRows, IKeyStore? keys, CancellationToken cancellationToken)
    {
        var rings = new Dictionary<Guid, KeyRing>();
        if (keys is null)
            return rings;
        var subjects = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var (tenant, row) in sealedRows)
        {
            if (row.Length == 0)
                continue;
            if (!subjects.TryGetValue(tenant, out var set))
                subjects[tenant] = set = [];
            set.UnionWith(row);
        }

        foreach (var (tenant, set) in subjects)
            rings[tenant] = await keys.Keys(tenant, set, create: false, cancellationToken).ConfigureAwait(false);
        return rings;
    }
}
