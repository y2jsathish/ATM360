namespace Atm360.AssetManagement;

public enum FleetError
{
    None = 0,
    Invalid,
    NotFound,
    Conflict,
    Duplicate,
    NotAllowed,
    NeedsApproval,
    Disabled,
}

public sealed record FleetResult<T>
{
    public bool Ok => Error == FleetError.None;

    public T? Value { get; init; }

    public FleetError Error { get; init; }

    public string? Message { get; init; }

    public static FleetResult<T> Success(T value) => new() { Value = value };

    public static FleetResult<T> Fail(FleetError error, string message) => new() { Error = error, Message = message };
}
