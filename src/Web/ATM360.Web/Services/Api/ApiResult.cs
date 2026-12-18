using System.Net;

namespace Atm360.Web.Services.Api;

public enum ApiFailure
{
    None,
    Unauthorized,
    Forbidden,
    NotFound,
    BadRequest,
    Conflict,
    RateLimited,

    /// <summary>The API could not be reached, timed out, or answered 5xx. This includes a database outage behind the API (health/ready 503).</summary>
    Unavailable,
    Cancelled,
}

public interface IApiResult
{
    bool Ok { get; }

    ApiFailure Failure { get; }

    string Message { get; }
}

public sealed record ApiResult<T>(T? Value, ApiFailure Failure, string? Detail, DateTimeOffset RetrievedUtc) : IApiResult
{
    public bool Ok => Failure == ApiFailure.None;

    public static ApiResult<T> Success(T v, DateTimeOffset now) => new(v, ApiFailure.None, null, now);

    public static ApiResult<T> Fail(ApiFailure f, string? detail, DateTimeOffset now) => new(default, f, detail, now);

    public string Message => Failure switch
    {
        ApiFailure.None => string.Empty,
        ApiFailure.Unauthorized => "Your session is not authorised for the ATM360 API. Sign in again.",
        ApiFailure.Forbidden => "Your role or scope does not allow this.",
        ApiFailure.NotFound => "Not found, or outside your scope.",
        ApiFailure.RateLimited => "Too many requests. Retrying shortly.",
        ApiFailure.Unavailable => "The ATM360 API is unavailable. Showing the last known data where there is any.",
        ApiFailure.Cancelled => "Cancelled.",
        _ => Detail ?? "The request was rejected.",
    };

    public static ApiFailure Classify(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => ApiFailure.Unauthorized,
        HttpStatusCode.Forbidden => ApiFailure.Forbidden,
        HttpStatusCode.NotFound => ApiFailure.NotFound,
        HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed => ApiFailure.Conflict,
        HttpStatusCode.TooManyRequests => ApiFailure.RateLimited,
        >= HttpStatusCode.InternalServerError => ApiFailure.Unavailable,
        _ => ApiFailure.BadRequest,
    };
}
