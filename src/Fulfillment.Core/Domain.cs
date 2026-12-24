namespace Fulfillment.Core;

/// <summary>Where an order is in its life. Shipped and Cancelled are final.</summary>
public enum OrderStatus { Received, Allocated, Backordered, Picking, Packed, Shipped, Cancelled }

/// <summary>What a warehouse or client can do to an order once it exists.</summary>
public enum OrderAction { Pick, Pack, Ship, Cancel }

public sealed record OrderLine(string Sku, int Quantity);

public sealed record StatusChange(OrderStatus Status, DateTimeOffset At, string? Note);

/// <summary>
/// An order as stored. Version is the optimistic-concurrency token: every committed change bumps it,
/// and a write that expects an older version is refused, so two requests can't both act on the same
/// snapshot.
/// </summary>
/// <summary>One box or pallet in a shipment. Weights in grams and sizes in millimetres, so nothing is lost to rounding.</summary>
public sealed record Package(int WeightGrams, int? LengthMm = null, int? WidthMm = null, int? HeightMm = null);

/// <summary>What the warehouse sends when it ships: the carrier, the tracking number and the packages.</summary>
public sealed record ShipmentDetails(string Carrier, string TrackingNumber, string? Service = null, string? TrackingUrl = null, IReadOnlyList<Package>? Packages = null);

/// <summary>How an order left the building, recorded on the order when it ships.</summary>
public sealed record Shipment(string Carrier, string TrackingNumber, string? Service, string? TrackingUrl, IReadOnlyList<Package> Packages, DateTimeOffset ShippedAt);

/// <summary>
/// One change to a SKU's stock, recorded in the same commit as the change itself, so the history can't
/// miss a change or show one that didn't happen. Kind is allocate, release, ship, restock or adjust.
/// </summary>
public sealed record StockMovement(
    string Id, string Sku, string Kind, int OnHandChange, int ReservedChange, int OnHandAfter, int ReservedAfter,
    string? OrderId, string? Note, string? Actor, DateTimeOffset At);

/// <summary>Where an order ships. Country is a two-letter ISO 3166 code such as "US".</summary>
public sealed record Address(string Name, string Line1, string? Line2, string City, string? Region, string PostalCode, string Country, string? Phone = null);

/// <summary>
/// What a client sends to place an order. Reference is the client's own id for it (a Shopify order number,
/// say), kept so either side can find the order by the other's id.
/// </summary>
public sealed record OrderRequest(IReadOnlyList<OrderLine> Lines, string? Reference = null, Address? ShipTo = null);

public sealed record Order(
    string Id,
    string ClientId,
    IReadOnlyList<OrderLine> Lines,
    OrderStatus Status,
    long Version,
    DateTimeOffset CreatedAt,
    IReadOnlyList<StatusChange> History,
    string? Reference = null,
    Address? ShipTo = null,
    Shipment? Shipment = null)
{
    public bool IsFinal => Status is OrderStatus.Shipped or OrderStatus.Cancelled;

    /// <summary>Whether this order's lines hold reserved stock right now.</summary>
    public bool HoldsStock => Status is OrderStatus.Allocated or OrderStatus.Picking or OrderStatus.Packed;

    public Order With(OrderStatus status, DateTimeOffset at, string? note = null) =>
        this with { Status = status, History = [.. History, new StatusChange(status, at, note)] };
}

/// <summary>
/// Stock for one SKU. Reserved units are promised to allocated orders but haven't left the building;
/// Available is what a new order can still get.
/// </summary>
public sealed record InventoryItem(string Sku, string Name, int OnHand, int Reserved, long Version)
{
    public int Available => OnHand - Reserved;
}

/// <summary>A client system that wants to hear about order changes.</summary>
public sealed record WebhookSubscription(string Id, string Url, string Secret, DateTimeOffset CreatedAt);

/// <summary>Something that happened to an order, written in the same commit as the change itself.</summary>
public sealed record OrderEvent(string Id, string Type, string OrderId, OrderStatus Status, long OrderVersion, DateTimeOffset At);

public enum DeliveryState { Pending, Delivered, Dead }

/// <summary>One event on its way to one subscriber: the outbox row the dispatcher works through.</summary>
public sealed record Delivery(
    string Id,
    string EventId,
    string SubscriptionId,
    DeliveryState State,
    int Attempts,
    DateTimeOffset NextAttemptAt,
    DateTimeOffset? DeliveredAt,
    string? LastError);

/// <summary>
/// What a client's Idempotency-Key was first used for. A retry with the same key and the same request
/// gets the original response back; the same key with a different request is refused.
/// </summary>
public sealed record IdempotencyRecord(string ClientId, string Key, string RequestHash, Order Response, DateTimeOffset CreatedAt);
