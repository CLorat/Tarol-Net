using System.Text.Json.Serialization;
using Tarol.Changes;
using Tarol.Primitives;
using Tarol.Queries;
using Tarol.Results;
using Tarol.StronglyTypedId;

namespace Tarol.Sagas.AotSmoke;

public partial class Order : AggregateRoot<Order>
{
    public bool Shipped { get; private set; }
    public bool Cancelled { get; private set; }

    public static Order Place(DateTimeOffset now)
    {
        var order = new Order(Id<Order>.New(now));
        order.Raise(new Placed(now.AddHours(1)));
        return order;
    }

    public Result Ship() => Cancelled || Shipped ? Result.Success() : Raise(new WasShipped());
    public Result CancelIfUnshipped(DateTimeOffset now) => Shipped || Cancelled ? Result.Success() : Raise(new WasCancelled());
    public Result Recall() => Raise(new Recalled());

    public sealed record Placed(DateTimeOffset ShipBy) : Event;
    public sealed record WasShipped : Event;
    public sealed record WasCancelled : Event;
    public sealed record Recalled : Event;
    private void On(Placed e) => Shipped = false;
    private void On(WasShipped e) => Shipped = true;
    private void On(WasCancelled e) => Cancelled = true;
    private void On(Recalled e) => Cancelled = true;
}

/// <summary>A reaction: placing an order ships it.</summary>
public sealed partial record ShipOrder(Id<Order> Order) : IChange<Order>
{
    [OnEvent<Order.Placed>]
    public static ShipOrder From(Order.Placed e, RecordedEvent recorded) => new((Id<Order>)recorded.StreamId);

    public Result Execute(Order order, ChangeContext context) => order.Ship();
}

/// <summary>A scheduled reaction: an hour later, cancel what did not ship.</summary>
public sealed partial record CancelUnshipped(Id<Order> Order) : IChange<Order>
{
    [OnEvent<Order.Placed>(DueAt = nameof(AotSmoke.Order.Placed.ShipBy))]
    public static CancelUnshipped From(Order.Placed e, RecordedEvent recorded) => new((Id<Order>)recorded.StreamId);

    public Result Execute(Order order, ChangeContext context) => order.CancelIfUnshipped(context.Now);
}

/// <summary>The orders, for the reading reaction.</summary>
[Projection("smoke-orders", Version = 1)]
public sealed partial record OrderRow(Guid Id, bool Shipped)
{
    public static OrderRow When(Order.Placed e, RecordedEvent r) => new(r.StreamId, false);
    public OrderRow When(Order.WasShipped e) => this with { Shipped = true };
}

/// <summary>A reading reaction (N-8): a recall cancels every unshipped order, one change per row of the query.</summary>
public sealed partial record CancelOrder(Id<Order> Order) : IChange<Order>
{
    [OnEvent<Order.Recalled>]
    public static IAsyncEnumerable<CancelOrder> From(Order.Recalled e, QueryRows rows)
        => rows.Rows<OrderRow>([new ColumnFilter("shipped", false)]).Select(r => new CancelOrder((Id<Order>)r.Id));

    public Result Execute(Order order, ChangeContext context) => order.CancelIfUnshipped(context.Now);
}

/// <summary>A reading change (N-35): an order is archived only when no order is left unshipped (the list counts them).</summary>
public sealed partial record ArchiveOrder(Id<Order> Order) : IReads<Order, QueryRows, long>
{
    public ValueTask<Result<long>> Read(QueryRows reader, Order aggregate, ChangeContext context, CancellationToken cancellationToken)
        => reader.Count<OrderRow>([new ColumnFilter("shipped", false)], cancellationToken);

    public Result Execute(Order aggregate, long data, ChangeContext context)
        => data > 0 ? Error.Conflict("Order.OthersUnshipped") : aggregate.Recall();
}

/// <summary>The services a reader is created from, without a container.</summary>
internal sealed class ReaderServices(IReadModels readModels, IProjectionPositions positions) : IServiceProvider
{
    public object? GetService(Type serviceType)
        => serviceType == typeof(IReadModels) ? readModels : serviceType == typeof(IProjectionPositions) ? positions : null;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Order.Placed))]
[JsonSerializable(typeof(Order.WasShipped))]
[JsonSerializable(typeof(Order.WasCancelled))]
[JsonSerializable(typeof(Order.Recalled))]
internal sealed partial class SmokeJson : JsonSerializerContext;
