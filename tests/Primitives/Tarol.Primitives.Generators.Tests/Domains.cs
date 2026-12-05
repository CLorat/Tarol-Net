namespace Tarol.Primitives.Generators.Tests;

internal static class Domains
{
    public const string Gallery = """
        using System.Linq;
        using Tarol.Primitives;
        using Tarol.Results;
        using Tarol.StronglyTypedId;

        namespace Museum;

        public partial class Gallery : AggregateRoot<Gallery>
        {
            public EntitySet<Room> Rooms { get; } = [];
            public string Name { get; private set; } = "";
            public static Gallery Open(string name) { var g = new Gallery(Id<Gallery>.New()); g.Raise(new Opened(name)); return g; }
            public Room AddRoom(string title) => Raise(new Room.Added(title));
            public sealed record Opened(string Name) : Event;
            private void On(Opened e) => Name = e.Name;
            [Invariant] private Result HasName() => Name.Length > 0 ? Result.Success() : Error.Conflict("Gallery.NoName");
        }

        public partial class Room : Entity<Gallery, Room>
        {
            public EntitySet<Artwork> Artworks { get; } = [];
            public string Title { get; private set; } = "";
            public decimal TotalValue { get; private set; }
            public Artwork Hang(string name) => Raise(new Artwork.Hung(name));
            public Success Close() => Raise(new Closed());
            public sealed record Added(string Title) : Created;
            public sealed record Closed : Deleted;
            private void On(Added e) => Title = e.Title;
            private void On(Artwork.Repriced e) => TotalValue = Artworks.Sum(static a => a.Price);
        }

        public partial class Artwork : Entity<Gallery, Artwork>
        {
            public decimal Price { get; private set; }
            public Success Reprice(decimal price) => Raise(new Repriced(price));
            public sealed record Hung(string Name) : Created;
            public sealed record Repriced(decimal Price) : Event;
            private void On(Repriced e) => Price = e.Price;
            [Invariant] private Result NotNegative() => Price >= 0 ? Result.Success() : Error.Conflict("Artwork.Negative");
        }
        """;

    public const string Orders = """
        using Tarol.Primitives;
        using Tarol.Results;
        using Tarol.StronglyTypedId;

        namespace Shop;

        public partial class Order : AggregateRoot<Order>
        {
            public EntitySet<Line> Lines { get; } = [];
            public EntityRef<Shipping> Shipping { get; } = new();
            private readonly EntitySet<Note> _notes = [];
            public Line Add(string sku) => Raise(new Line.Added(sku));
            public Shipping ShipTo(string address) => Raise(new Shipping.Assigned(address));
            public Note Annotate(string text) => Raise(new Note.OnOrder(text));
        }

        public partial class Line : Entity<Order, Line>
        {
            private Line(Id<Line> id, Order root) : base(id, root) { }
            public EntitySet<Note> Notes { get; } = [];
            public string Sku { get; private set; } = "";
            public sealed record Added(string Sku) : Created;
            [EventType("shop.order.line_removed", 2)] public sealed record Removed : Deleted;
            private void On(Added e) => Sku = e.Sku;
        }

        public partial class Shipping : Entity<Order, Shipping>
        {
            public string Address { get; private set; } = "";
            public sealed record Assigned(string Address) : Created;
            public sealed record Cancelled : Deleted;
            private void On(Assigned e) => Address = e.Address;
        }

        public partial class Note : Entity<Order, Note>
        {
            public sealed record OnOrder(string Text) : CreatedIn<Order>;
            public sealed record OnLine(string Text) : CreatedIn<Line>;
        }
        """;

    public const string Nested = """
        using Tarol.Primitives;

        namespace Outer.Space
        {
            public static partial class Domain
            {
                public partial class Station : AggregateRoot<Station>
                {
                    public EntitySet<Module> Modules { get; } = [];
                    public int Count { get; private set; }
                    private void On(Module.Docked e) => Count++;
                }

                public partial class Module : Entity<Station, Module>
                {
                    public sealed record Docked : Created;
                }
            }
        }

        namespace Elsewhere
        {
            public abstract record ModuleEvent : Outer.Space.Domain.Module.Event;
            public sealed record Repaired(int Hours) : ModuleEvent;
        }

        namespace Outer.Space
        {
            public static partial class Domain
            {
                public partial class Module
                {
                    public int Hours { get; private set; }
                    private void On(Elsewhere.ModuleEvent e) => Hours++;
                }
            }
        }
        """;

    public const string Lifecycle = """
        using System.Linq;
        using Tarol.Primitives;
        using Tarol.Results;
        using Tarol.StronglyTypedId;

        namespace Auctions;

        [Lifecycle]
        public enum AuctionStatus { [To(Closed)] Open, [To(Settled)] Closed, Settled }

        [Lifecycle]
        public enum BidStatus { [To(Withdrawn, Won)] Active, Withdrawn, Won }

        [Lifecycle]
        public enum Payout { [To(Due)] None, Due }

        public partial class Auction : AggregateRoot<Auction>
        {
            [Lifecycle]
            internal enum Phase { [To(Late)] Early, Late }

            public AuctionStatus Status { get; private set; }
            public Payout Payout { get; private set; }
            internal Phase Stage { get; private set; }
            public decimal Price { get; private set; }
            public EntitySet<Bid> Bids { get; } = [];

            public static Auction Open() { var a = new Auction(Id<Auction>.New()); a.Raise(new Opened(1)); return a; }
            public Result Close() => Status.RequireTransitionTo(AuctionStatus.Closed).Bind(() => Raise(new Closed()));
            public Result Settle() => Status.CanTransitionTo(AuctionStatus.Settled) ? Raise(new Settled()) : Error.Conflict("Auction.NotClosed");
            public Bid Bid(decimal amount) => Raise(new Bid.Placed(amount));
            public Success Late() => Raise(new Lated());

            public sealed record Opened(decimal Price) : Event;
            [Transition<AuctionStatus>(AuctionStatus.Open, AuctionStatus.Closed)] public sealed record Closed : Event;
            [Transition<AuctionStatus>(AuctionStatus.Closed, AuctionStatus.Settled)] public sealed record Settled : Event;
            public sealed record Lated : Event;

            private void On(Opened e) => Price = e.Price;
            private void On(Closed e) { _ = e; Status = AuctionStatus.Closed; }
            private void On(Settled e) { _ = e; Settle(AuctionStatus.Settled); }
            private void On(Lated e) { _ = e; Stage = Phase.Late; }
            private void On(Bid.Won e) { _ = e; Payout = Payout.Due; }
            private void Settle(AuctionStatus status) => Status = status;
        }

        public partial class Bid : Entity<Auction, Bid>
        {
            public decimal Amount { get; private set; }
            public BidStatus Status { get; private set; }
            public Result Withdraw() => Status.CanTransitionTo(BidStatus.Withdrawn) ? Raise(new Withdrawn()) : Error.Conflict("Bid.NotActive");
            public Success Win() => Raise(new Won());
            public Success Raise() => Raise(new Raised(Amount + 1));
            public sealed record Placed(decimal Amount) : Created;
            [Transition<BidStatus>(BidStatus.Active, BidStatus.Withdrawn)] public sealed record Withdrawn : Event;
            [Transition<BidStatus>(BidStatus.Active, BidStatus.Won)] public sealed record Won : Event;
            public sealed record Raised(decimal Amount) : Event;
            private void On(Placed e) => Amount = e.Amount;
            private void On(Withdrawn e) { _ = e; Status = BidStatus.Withdrawn; }
            private void On(Won e) { _ = e; Status = BidStatus.Won; }
            private void On(Raised e) => Amount = e.Amount;
        }
        """;

    /// <summary>Step 16A: personal data in events (stream id, a Guid and an Id&lt;T&gt; subject, a pinned JSON name), in the root's and entities' state, and a retention.</summary>
    public const string Personal = """
        using System;
        using System.Collections.Generic;
        using System.Text.Json.Serialization;
        using Tarol.Primitives;
        using Tarol.StronglyTypedId;

        namespace Crm;

        public sealed record Address(string Street, string City);

        [Retention(Days = 365)]
        public partial class Customer : AggregateRoot<Customer>
        {
            public EntitySet<Contact> Contacts { get; } = [];
            public EntityRef<Card> Card { get; } = new();
            [PersonalData] public string? Name { get; private set; }
            [PersonalData] public Address? Home { get; private set; }
            public string Country { get; private set; } = "";
            public Guid Referrer { get; private set; }
            [PersonalData(Subject = nameof(Referrer))] public string? ReferrerNote { get; private set; }

            public sealed record Registered([property: PersonalData] string? Name, [property: PersonalData, JsonPropertyName("addr")] Address? Home, string Country) : Event;
            public sealed record Referred(Guid By, [property: PersonalData(Subject = nameof(Referred.By))] string? Note) : Event;
            public sealed record Tagged([PersonalData] List<string>? Tags, Id<Customer> Partner, [property: PersonalData(Subject = nameof(Tagged.Partner))] string? PartnerNote) : Event;
            public sealed record Renamed(string Plain) : Event;

            private void On(Registered e) { Name = e.Name; Home = e.Home; Country = e.Country; }
            private void On(Referred e) { Referrer = e.By; ReferrerNote = e.Note; }
            private void On(Tagged e) { }
            private void On(Renamed e) { }
        }

        public partial class Contact : Entity<Customer, Contact>
        {
            [PersonalData] public string? Phone { get; private set; }
            public string Kind { get; private set; } = "";
            public sealed record Added([property: PersonalData] string? Phone, string Kind) : Created;
            private void On(Added e) { Phone = e.Phone; Kind = e.Kind; }
        }

        public partial class Card : Entity<Customer, Card>
        {
            [PersonalData] private string? _number;
            public sealed record Issued([property: PersonalData] string? Number) : Created;
            private void On(Issued e) => _number = e.Number;
        }
        """;
    /// <summary>C-16: unique keys: one member, two members with a release state, a pinned name and error, ignoring case, an id member.</summary>
    public const string Unique = """
        using Tarol.Primitives;
        using Tarol.StronglyTypedId;

        namespace Catalogue;

        [Lifecycle]
        public enum ComponentState { [To(Decommissioned)] Active, Decommissioned }

        public partial class SoftwareSystem : AggregateRoot<SoftwareSystem>
        {
            public string Name { get; private set; } = "";
            public sealed record Registered(string Name) : Event;
            private void On(Registered e) => Name = e.Name;
        }

        [Unique(nameof(Name), Error = "Component.NameTaken", Comparison = UniqueComparison.OrdinalIgnoreCase)]
        [Unique(nameof(System), nameof(Name), Name = "name-in-system", Error = "Component.NameTakenInSystem", ReleasedIn = [nameof(ComponentState.Decommissioned)])]
        [Unique(nameof(_code))]
        public partial class Component : AggregateRoot<Component>
        {
            private string? _code;
            public Id<SoftwareSystem> System { get; private set; }
            public string Name { get; private set; } = "";
            public ComponentState State { get; private set; }

            public sealed record Added(Id<SoftwareSystem> System, string Name, string? Code) : Event;
            public sealed record Decommissioned : Event;

            private void On(Added e) { System = e.System; Name = e.Name; _code = e.Code; }
            private void On(Decommissioned e) { _ = e; State = ComponentState.Decommissioned; }
        }
        """;
}
