using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Tarol.Kernel;
using Tarol.Options;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.Security;
using Tarol.StronglyTypedId;
using Tarol.Validations;

namespace Tarol.Changes.AspNetCore.Tests;

// ── user code: changes with their HTTP entries (C-5: attributes on the change) ─────────────────────────────────────────

[Endpoint("POST /auctions", Policy = "auctions:write")]
public sealed partial record CreateAuction(Title Title, Amount Reserve, DateTimeOffset EndsAt) : ICreation<Auction>, IValidatable
{
    public Result<Auction> Execute(ChangeContext context)
        => Auction.Create(context.Operation.Actor.Id, Title, Reserve, EndsAt, context.Now);
}

/// <summary>TN-2: the tenant's one house, created with the tenant's id.</summary>
[Endpoint("POST /house")]
public sealed partial record OpenHouse(string Name) : ICreation<House>
{
    public Result<House> Execute(ChangeContext context) => House.Open(context.Operation, Name);
}

/// <summary>TN-2: no Id&lt;House&gt; member and no {id}: the pipeline loads the caller's tenant's house.</summary>
[Endpoint("PUT /house/name")]
public sealed partial record RenameHouse(string Name) : IChange<House>
{
    public Result Execute(House house, ChangeContext context) => house.Rename(Name);
}

[Endpoint("POST /auctions/{auction}/bids", Policy = "auctions:bid")]
public sealed partial record PlaceBid(Id<Auction> Auction, Amount Amount) : IChange<Auction>, IValidatable
{
    public Result Execute(Auction auction, ChangeContext context) => auction.PlaceBid(context.Operation.Actor.Id, Amount, context.Now).ToResult();
}

[Endpoint("POST /auctions/{auction}/close", Policy = "auctions:write")]
public sealed partial record CloseAuction(Id<Auction> Auction) : IChange<Auction>, IValidatable
{
    public Result Execute(Auction auction, ChangeContext context) => auction.Close(context.Now);
}

/// <summary>No Policy: the default policy (an authenticated caller); the benchmark's endpoint.</summary>
[Endpoint("POST /auctions/{auction}/watch")]
public sealed partial record WatchAuction(Id<Auction> Auction, string Note) : IChange<Auction>
{
    public Result Execute(Auction auction, ChangeContext context) => auction.Watch(Note);
}

/// <summary>
/// BC-4: rules on an IValidatable input's own members, a multi-field value object, a list with Count, an e-mail value object;
/// a list of ids whose items are described (Tarol-Atlas Net 05).
/// </summary>
[Endpoint("POST /auctions/{auction}/offers")]
public sealed partial record MakeOffer(Id<Auction> Auction, [Length(2, 40)] string Note, Price Price, [Count(1, 3)] IReadOnlyList<Contact> Contacts,
    IReadOnlyList<Id<Auction>> Related) : IChange<Auction>, IValidatable
{
    public Result Execute(Auction auction, ChangeContext context) => auction.Watch(Note);
}

/// <summary>A JSON name of its own, an optional member with a default, a PUT.</summary>
[Endpoint("PUT /auctions/{auction}/title")]
public sealed partial record RenameAuction(Id<Auction> Auction, [property: JsonPropertyName("new_title")] Title Title, string Reason = "none") : IChange<Auction>, IValidatable
{
    public Result Execute(Auction auction, ChangeContext context) => auction.Watch(Reason);
}

/// <summary>A type the client has in an npm package, with a converter that gives it another name in JSON than in C#.</summary>
[Endpoint("PUT /auctions/{auction}/frame")]
public sealed partial record FrameAuction(Id<Auction> Auction, Frame Frame) : IChange<Auction>
{
    public Result Execute(Auction auction, ChangeContext context) => auction.Watch($"{Frame.Width} mm");
}

[ClientType("Moulding", "@artflow/frames"), JsonConverter(typeof(FrameConverter))]
public sealed record Frame(int Width);

public sealed class FrameConverter : JsonConverter<Frame>
{
    public override Frame Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => JsonElement.ParseValue(ref reader) is { ValueKind: JsonValueKind.Object } frame && frame.TryGetProperty("mm", out var width) && width.TryGetInt32(out var mm) ? new Frame(mm) : throw new JsonException();

    public override void Write(Utf8JsonWriter writer, Frame value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("mm", value.Width);
        writer.WriteEndObject();
    }
}

/// <summary>An input with records in it, in every way one can hold them.</summary>
[Endpoint("PUT /auctions/{auction}/catalogue")]
public sealed partial record WriteCatalogue(Id<Auction> Auction, CatalogueEntry Entry, IReadOnlyList<CatalogueEntry>? More = null, CatalogueEntry[]? Others = null,
    IReadOnlyDictionary<string, CatalogueEntry>? Walls = null, CatalogueSection? Section = null, CatalogueSpot? Spot = null, Frame? Frame = null, CatalogueTags? Tags = null,
    CatalogueNotes? Notes = null, CatalogueMedia? Media = null, IReadOnlyList<CatalogueSpot?>? Spots = null) : IChange<Auction>
{
    public Result Execute(Auction auction, ChangeContext context) => auction.Watch(Entry.Artist ?? "no artist");
}

public sealed record CatalogueEntry(int Number, string? Artist = null, [property: JsonPropertyName("sub_title")] string? Subtitle = null)
{
    public string? Hint { get; init; }

    [JsonConverter(typeof(StampConverter))]
    public CatalogueMark? Stamp { get; init; }

    public string Label => $"{Number} {Subtitle}";

    [JsonIgnore]
    public string? Secret { get; init; }
}

/// <summary>A record that holds itself: as deep as somebody writes it.</summary>
public sealed record CatalogueSection(string Name, IReadOnlyList<CatalogueSection>? Sections = null)
{
    public Option<CatalogueMark> Mark { get; init; }
}

public sealed record CatalogueMark(string Name);

/// <summary>Reads a mark its own way, on one member only.</summary>
public sealed class StampConverter : JsonConverter<CatalogueMark>
{
    public override CatalogueMark Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => new(JsonElement.ParseValue(ref reader).GetProperty("printed").GetString()!);

    public override void Write(Utf8JsonWriter writer, CatalogueMark value, JsonSerializerOptions options) => throw new NotSupportedException();
}

public readonly record struct CatalogueSpot(int X, int Y);

public sealed record CatalogueTags(string First)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Others { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
public sealed record CatalogueNotes(string First, CatalogueEntry? Entry = null);

[JsonDerivedType(typeof(CataloguePicture), "picture")]
public record CatalogueMedia(string Name);

public sealed record CataloguePicture(string Name, int Width) : CatalogueMedia(Name);

/// <summary>An endpoint without any resource handler: fail closed (403), never "allowed because nobody said no".</summary>
[Endpoint("POST /auctions/{auction}/touch")]
public sealed partial record TouchAuction(Id<Auction> Auction) : IChange<Auction>
{
    public Result Execute(Auction auction, ChangeContext context) => auction.Watch("touch");
}

/// <summary>The payment webhook: two contract versions, each mapped by its own From factory (anti-corruption layer).</summary>
public sealed partial record RecordPayment(Id<Auction> Auction, Amount Amount, string PaymentId) : IChange<Auction>, IValidatable
{
    [Webhook("payments", "payment.succeeded", Version = "2")]
    public static RecordPayment From(PaymentSucceededV2 p) => new((Id<Auction>)p.Reference, new Amount(p.Amount), p.PaymentId);

    [Webhook("payments", "payment.succeeded", Version = "1")]
    public static RecordPayment From(PaymentSucceededV1 p) => new((Id<Auction>)p.Order, new Amount(p.Cents / 100m), p.Id);

    public Result Execute(Auction auction, ChangeContext context) => auction.RecordPayment(Amount, PaymentId);
}

/// <summary>A reaction (step 9): the worker process runs it after the API committed Auction.Closed.</summary>
public sealed partial record MarkPayoutDue(Guid Auction, decimal Amount) : ICreation<Payout>
{
    [OnEvent<Auction.Closed>]
    public static MarkPayoutDue From(Auction.Closed e, RecordedEvent recorded) => new(recorded.StreamId, 0);

    public Result<Payout> Execute(ChangeContext context) => Payout.MarkDue(Auction, Amount, context.Now);
}

// ── user code: authorization (AZ-D) = the app's role map (in Program.cs) + row rules on the loaded aggregate ──────────

/// <summary>Row rule: a seller closes only their own auction; an admin closes any auction of the tenant (another tenant's
/// is never loaded). Deny wins over every grant; the role map alone would let every seller close every auction.</summary>
public sealed class CloseAuctionRule : ChangeHandler<CloseAuction, Auction>
{
    protected override Task Handle(AuthorizationHandlerContext context, ChangeRequirement requirement, CloseAuction change, Auction auction)
    {
        if (context.User.FindFirst("sub")?.Value != auction.Seller && !context.User.IsInRole("admin"))
            Deny(context, "Auction.NotSeller");
        return Task.CompletedTask;
    }
}

/// <summary>Row rule on a creation (the new aggregate): a seller may hold at most a reserve of 100 000 without the "dealer" role.</summary>
public sealed class CreateAuctionRule : ChangeHandler<CreateAuction, Auction>
{
    protected override Task Handle(AuthorizationHandlerContext context, ChangeRequirement requirement, CreateAuction change, Auction auction)
    {
        if (auction.Reserve > 100_000 && !context.User.IsInRole("dealer"))
            Deny(context, "Auction.ReserveLimit");
        return Task.CompletedTask;
    }
}

/// <summary>Row grant: the seller may read their own auction without the reader role (an ownership grant, not a role).</summary>
public sealed class ReadOwnAuction : ChangeHandler<Read<Auction>, Auction>
{
    protected override Task Handle(AuthorizationHandlerContext context, ChangeRequirement requirement, Read<Auction> change, Auction auction)
    {
        if (context.User.FindFirst("sub")?.Value == auction.Seller)
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

/// <summary>TN-50 (S-1): a capability link, anonymous; the tenant and the token are the route's.</summary>
[Endpoint("POST /links/{tenant}/{token}/close", Capability = true)]
public sealed partial record CloseAuctionByLink(Id<Auction> Auction) : IChange<Auction>
{
    public Result Execute(Auction auction, ChangeContext context) => auction.Close(context.Now);
}

/// <summary>The links of the tests: "open-sesame" opens the auction it was made for, "used" is unknown, "late" has expired.</summary>
public sealed class LinkCheck : ICapabilityCheck
{
    public System.Collections.Concurrent.ConcurrentQueue<CapabilityRequest> Asked { get; } = new();

    /// <summary>The auction "open-sesame" was made for.</summary>
    public Id<Auction>? Opens { get; set; }

    public ValueTask<Result<CapabilityGrant>> Check(CapabilityRequest request, CancellationToken cancellationToken)
    {
        Asked.Enqueue(request);
        return ValueTask.FromResult<Result<CapabilityGrant>>(request.Token switch
        {
            "open-sesame" when Opens is { } auction => CapabilityGrant.For(Tarol.Kernel.Actor.System("Links"), auction),   // stored with the token, not the request's id
            "late" => Error.Gone("Link.Expired"),
            _ => Error.NotFound("Link.NotFound"),
        });
    }
}
