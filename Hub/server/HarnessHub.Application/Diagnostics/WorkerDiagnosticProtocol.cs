using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HarnessHub.Application.Diagnostics;

/// <summary>
/// The only diagnostic shape a tenant worker may send to the gateway. Every field is an explicit
/// allowlisted diagnostic value; message bodies, headers, credentials and exception text have no
/// representation here.
/// </summary>
public sealed record WorkerDiagnosticMessage
{
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("request_id")]
    public string? RequestId { get; init; }

    [JsonPropertyName("method")]
    public string? Method { get; init; }

    [JsonPropertyName("route")]
    public string? Route { get; init; }

    [JsonPropertyName("service")]
    public string? Service { get; init; }

    [JsonPropertyName("operation")]
    public string? Operation { get; init; }

    [JsonPropertyName("status")]
    public int? Status { get; init; }

    [JsonPropertyName("result_code")]
    public string? ResultCode { get; init; }

    [JsonPropertyName("elapsed_ms")]
    public double? ElapsedMs { get; init; }

    [JsonPropertyName("open_ms")]
    public double? OpenMs { get; init; }

    [JsonPropertyName("begin_ms")]
    public double? BeginMs { get; init; }

    [JsonPropertyName("save_ms")]
    public double? SaveMs { get; init; }

    [JsonPropertyName("commit_ms")]
    public double? CommitMs { get; init; }

    [JsonPropertyName("busy")]
    public long? Busy { get; init; }

    [JsonPropertyName("locked")]
    public long? Locked { get; init; }

    [JsonPropertyName("stream")]
    public bool? Stream { get; init; }

    [JsonPropertyName("aborted")]
    public bool? Aborted { get; init; }

    [JsonPropertyName("phase")]
    public string? Phase { get; init; }

    [JsonPropertyName("code")]
    public int? Code { get; init; }

    [JsonPropertyName("busy_total")]
    public long? BusyTotal { get; init; }

    [JsonPropertyName("locked_total")]
    public long? LockedTotal { get; init; }

    public static WorkerDiagnosticMessage FromRequest(RequestDiagnosticRecord record) => new()
    {
        Kind = "request",
        RequestId = record.RequestId,
        Method = record.Method,
        Route = record.Route,
        Service = record.Service,
        Operation = record.Operation,
        Status = record.Status,
        ResultCode = record.ResultCode,
        ElapsedMs = record.ElapsedMs,
        OpenMs = record.OpenMs,
        BeginMs = record.BeginMs,
        SaveMs = record.SaveMs,
        CommitMs = record.CommitMs,
        Busy = record.Busy,
        Locked = record.Locked,
        Stream = record.Stream,
        Aborted = record.Aborted
    };

    public static WorkerDiagnosticMessage FromStream(RequestDiagnosticRecord record) => new()
    {
        Kind = "stream",
        RequestId = record.RequestId,
        Method = record.Method,
        Route = record.Route,
        Service = record.Service,
        Operation = record.Operation,
        Status = record.Status,
        ResultCode = record.ResultCode,
        ElapsedMs = record.ElapsedMs,
        Busy = 0,
        Locked = 0,
        Stream = true,
        Aborted = record.Aborted
    };

    public static WorkerDiagnosticMessage FromStorageBusy(StorageBusyDiagnosticRecord record) => new()
    {
        Kind = "sqlite_busy",
        RequestId = record.RequestId,
        Phase = record.Phase,
        Code = record.Code,
        BusyTotal = record.BusyTotal,
        LockedTotal = record.LockedTotal
    };
}

public static class WorkerDiagnosticProtocol
{
    public const string Prefix = "HARNESSHUB_DIAG/v1 ";

    public const int MaxLineLength = 4096;

    private const int MaxRequestIdLength = 64;
    private const int MaxMethodLength = 16;
    private const int MaxRouteLength = 256;
    private const int MaxServiceLength = 64;
    private const int MaxOperationLength = 64;
    private const int MaxResultCodeLength = 64;
    private const long MaxCount = 1_000_000_000;
    private const double MaxMilliseconds = 7 * 24 * 60 * 60 * 1000d;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Serialize(WorkerDiagnosticMessage message) =>
        Prefix + JsonSerializer.Serialize(message, SerializerOptions);

    public static bool TryParse(string line, [NotNullWhen(true)] out WorkerDiagnosticMessage? message)
    {
        message = null;
        if (line.Length <= Prefix.Length || line.Length > MaxLineLength ||
            !line.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            message = JsonSerializer.Deserialize<WorkerDiagnosticMessage>(
                line.AsSpan(Prefix.Length), SerializerOptions);
        }
        catch (JsonException)
        {
            message = null;
            return false;
        }

        if (message is null || !IsValid(message))
        {
            message = null;
            return false;
        }

        return true;
    }

    private static bool IsValid(WorkerDiagnosticMessage message) => message.Kind switch
    {
        "request" => IsRequest(message) &&
            message.Stream == false &&
            IsMilliseconds(message.OpenMs) &&
            IsMilliseconds(message.BeginMs) &&
            IsMilliseconds(message.SaveMs) &&
            IsMilliseconds(message.CommitMs),
        "stream" => IsRequest(message) &&
            message.Stream == true &&
            OptionalMilliseconds(message.OpenMs) &&
            OptionalMilliseconds(message.BeginMs) &&
            OptionalMilliseconds(message.SaveMs) &&
            OptionalMilliseconds(message.CommitMs),
        "sqlite_busy" => message.Phase is "open" or "begin" or "save" or "commit" &&
            message.Code is 5 or 6 &&
            OptionalSafe(message.RequestId, MaxRequestIdLength) &&
            message.BusyTotal is >= 0 and <= MaxCount &&
            message.LockedTotal is >= 0 and <= MaxCount,
        _ => false
    };

    private static bool IsRequest(WorkerDiagnosticMessage message) =>
        Safe(message.RequestId, MaxRequestIdLength) &&
        Safe(message.Method, MaxMethodLength) &&
        Safe(message.Route, MaxRouteLength) &&
        OptionalSafe(message.Service, MaxServiceLength) &&
        OptionalSafe(message.Operation, MaxOperationLength) &&
        message.Status is >= 100 and <= 599 &&
        OptionalSafe(message.ResultCode, MaxResultCodeLength) &&
        IsMilliseconds(message.ElapsedMs) &&
        message.Busy is >= 0 and <= MaxCount &&
        message.Locked is >= 0 and <= MaxCount &&
        message.Stream is not null &&
        message.Aborted is not null;

    private static bool OptionalMilliseconds(double? value) => value is null || IsMilliseconds(value);

    private static bool IsMilliseconds(double? value) =>
        value is { } milliseconds && double.IsFinite(milliseconds) && milliseconds >= 0 &&
        milliseconds <= MaxMilliseconds;

    private static bool OptionalSafe(string? value, int maxLength) =>
        value is null || Safe(value, maxLength);

    private static bool Safe(string? value, int maxLength) =>
        value is { Length: > 0 } && value.Length <= maxLength &&
        value.All(character => character is >= ' ' and <= '~');
}
