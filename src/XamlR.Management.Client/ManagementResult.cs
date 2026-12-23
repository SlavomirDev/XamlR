using System.Net;
using XamlR.Protocol.Management;

namespace XamlR.Management.Client;

/// <summary>Outcome kind of a save (<c>PUT</c>) through the management API.</summary>
public enum SaveStatus
{
    /// <summary>HTTP 201: a new record was created.</summary>
    Created,

    /// <summary>HTTP 200: an existing record was replaced.</summary>
    Replaced,

    /// <summary>HTTP 409: the expected ETag did not match; <see cref="SaveResult{T}.Current"/> holds the stored record when the server sent it.</summary>
    Conflict,

    /// <summary>HTTP 422: the server rejected the XAML; see <see cref="SaveResult{T}.Report"/>.</summary>
    Invalid,
}

/// <summary>Outcome of a save: the stored value, the current record on a conflict, or the server's validation report.</summary>
/// <typeparam name="T">Stored value type (<see cref="ScreenRecord"/> or <see cref="ResourcePackRecord"/>).</typeparam>
public sealed class SaveResult<T>
    where T : class
{
    private SaveResult(SaveStatus status, T? value, T? current, ValidationReport? report)
    {
        Status = status;
        Value = value;
        Current = current;
        Report = report;
    }

    /// <summary>What happened.</summary>
    public SaveStatus Status { get; }

    /// <summary>Whether the value was stored (<see cref="SaveStatus.Created"/> or <see cref="SaveStatus.Replaced"/>).</summary>
    public bool IsSuccess => Status is SaveStatus.Created or SaveStatus.Replaced;

    /// <summary>The stored value when <see cref="IsSuccess"/>.</summary>
    public T? Value { get; }

    /// <summary>The record currently stored on the server when <see cref="Status"/> is <see cref="SaveStatus.Conflict"/> (if the server sent it).</summary>
    public T? Current { get; }

    /// <summary>The server's report when <see cref="Status"/> is <see cref="SaveStatus.Invalid"/>.</summary>
    public ValidationReport? Report { get; }

    /// <summary>Creates a successful result.</summary>
    /// <param name="created"><see langword="true"/> for 201 Created.</param>
    /// <param name="value">Stored value.</param>
    public static SaveResult<T> Saved(bool created, T value)
        => new(created ? SaveStatus.Created : SaveStatus.Replaced, value ?? throw new ArgumentNullException(nameof(value)), null, null);

    /// <summary>Creates a conflict result.</summary>
    /// <param name="current">Record currently stored, if known.</param>
    public static SaveResult<T> Conflicted(T? current) => new(SaveStatus.Conflict, null, current, null);

    /// <summary>Creates a rejected result.</summary>
    /// <param name="report">Server report.</param>
    public static SaveResult<T> Rejected(ValidationReport report) => new(SaveStatus.Invalid, null, null, report ?? throw new ArgumentNullException(nameof(report)));
}

/// <summary>Outcome of <see cref="XamlRManagementClient.DeleteScreenAsync"/>.</summary>
public enum DeleteStatus
{
    /// <summary>HTTP 204: deleted.</summary>
    Deleted,

    /// <summary>HTTP 404: there was nothing to delete.</summary>
    NotFound,

    /// <summary>HTTP 409: the expected ETag did not match (someone changed the screen).</summary>
    Conflict,
}

/// <summary>The server's resource pack with its concurrency token.</summary>
public sealed class ResourcePackRecord
{
    /// <summary>Pack version (content hash).</summary>
    public string Version { get; set; } = string.Empty;

    /// <summary><c>ResourceDictionary</c> XAML.</summary>
    public string Xaml { get; set; } = string.Empty;

    /// <summary>Concurrency token: the response's <c>ETag</c> header (unquoted), or <see cref="Version"/> when the header is absent.</summary>
    public string ETag { get; set; } = string.Empty;
}

/// <summary>A management API call failed for a reason other than validation or a conflict (transport error, 401/403/5xx, unreadable body).</summary>
public sealed class XamlRManagementException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="statusCode">HTTP status, or <see langword="null"/> when no response was received.</param>
    /// <param name="message">Description.</param>
    /// <param name="responseBody">Response body (truncated), if any.</param>
    /// <param name="innerException">Cause, if any.</param>
    public XamlRManagementException(HttpStatusCode? statusCode, string message, string? responseBody, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }

    /// <summary>HTTP status, or <see langword="null"/> when no response was received.</summary>
    public HttpStatusCode? StatusCode { get; }

    /// <summary>Response body (truncated to 4 KB), if any.</summary>
    public string? ResponseBody { get; }
}
