namespace Fulfillment.Core;

public enum ErrorKind
{
    Validation,
    NotFound,
    InvalidTransition,
    /// <summary>The caller's If-Match version is stale.</summary>
    PreconditionFailed,
    /// <summary>An Idempotency-Key was reused for a different request.</summary>
    IdempotencyMismatch,
    /// <summary>Too much contention: the change kept losing races. Safe to retry.</summary>
    Contention,
}

public sealed record Error(ErrorKind Kind, string Message, IReadOnlyDictionary<string, string[]>? Fields = null);

/// <summary>A value or an error, so expected failures don't travel as exceptions.</summary>
public readonly record struct Result<T>(T? Value, Error? Error)
{
    public bool Ok => Error is null;
    public static Result<T> Success(T value) => new(value, null);
    public static Result<T> Fail(ErrorKind kind, string message, IReadOnlyDictionary<string, string[]>? fields = null) => new(default, new Error(kind, message, fields));
    public static implicit operator Result<T>(Error e) => new(default, e);
}

/// <summary>Attempts counts the commits it took: more than 1 means the order lost a race and retried.</summary>
public sealed record PlaceOrderResult(Order Order, bool Replayed, int Attempts = 1);

public sealed record RestockResult(InventoryItem Item, IReadOnlyList<Order> Allocated);
