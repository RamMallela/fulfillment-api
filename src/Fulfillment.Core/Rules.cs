namespace Fulfillment.Core;

/// <summary>
/// The order lifecycle as a table. Allocation and backordering are decided by stock, not by a caller,
/// so they aren't actions here; everything a caller can ask for is.
/// </summary>
public static class OrderRules
{
    static readonly Dictionary<(OrderStatus From, OrderAction Action), OrderStatus> Moves = new()
    {
        [(OrderStatus.Allocated, OrderAction.Pick)] = OrderStatus.Picking,
        [(OrderStatus.Picking, OrderAction.Pack)] = OrderStatus.Packed,
        [(OrderStatus.Packed, OrderAction.Ship)] = OrderStatus.Shipped,
        [(OrderStatus.Received, OrderAction.Cancel)] = OrderStatus.Cancelled,
        [(OrderStatus.Allocated, OrderAction.Cancel)] = OrderStatus.Cancelled,
        [(OrderStatus.Backordered, OrderAction.Cancel)] = OrderStatus.Cancelled,
        [(OrderStatus.Picking, OrderAction.Cancel)] = OrderStatus.Cancelled,
        [(OrderStatus.Packed, OrderAction.Cancel)] = OrderStatus.Cancelled,
    };

    public static bool TryMove(OrderStatus from, OrderAction action, out OrderStatus to) =>
        Moves.TryGetValue((from, action), out to);

    /// <summary>The actions allowed from a status, in lifecycle order.</summary>
    public static IReadOnlyList<OrderAction> Allowed(OrderStatus from) =>
        Enum.GetValues<OrderAction>().Where(a => Moves.ContainsKey((from, a))).ToList();

    /// <summary>Why an action isn't allowed, in words a client developer can act on.</summary>
    public static string Explain(OrderStatus from, OrderAction action)
    {
        var verb = action.ToString().ToLowerInvariant();
        var state = from.ToString().ToLowerInvariant();
        if (from is OrderStatus.Shipped or OrderStatus.Cancelled)
            return $"The order is {state}, which is final: it can't be {Past(action)}.";
        var allowed = Allowed(from);
        var next = allowed.Count == 0 ? "nothing" : string.Join(" or ", allowed.Select(a => a.ToString().ToLowerInvariant()));
        return action switch
        {
            OrderAction.Ship when from is OrderStatus.Allocated or OrderStatus.Picking => $"Can't ship an order that's {state}: it has to be packed first.",
            OrderAction.Pack when from is OrderStatus.Allocated => "Can't pack an order that hasn't been picked yet.",
            OrderAction.Pick when from is OrderStatus.Backordered => "Can't pick a backordered order: it has no stock reserved yet. It will be allocated when stock arrives.",
            _ => $"Can't {verb} an order that's {state}. From {state} you can {next}.",
        };
    }

    static string Past(OrderAction a) => a switch
    {
        OrderAction.Pick => "picked",
        OrderAction.Pack => "packed",
        OrderAction.Ship => "shipped",
        _ => "cancelled",
    };

    public const int MaxLines = 50;
    public const int MaxQuantity = 1000;
}
