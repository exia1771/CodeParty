using System.Buffers.Binary;
using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>A transient frame or draft snapshot of the Receiver's own isolated project browser. Not a chat attachment.</summary>
public sealed record BrowserPreviewReport
{
    public required Guid MembershipId { get; init; }
    public required Guid ReceiverInstanceId { get; init; }
    public required long Generation { get; init; }
    public Guid? WorkspaceRequestId { get; init; }
    public Guid? BranchId { get; init; }
    public required Guid PreviewId { get; init; }
    /// <summary>browser (legacy default) or web-draft; invariant for a preview ID.</summary>
    public string Kind { get; init; } = "browser";
    public required string State { get; init; }
    public required long Sequence { get; init; }
    public required string Title { get; init; }
    public required string Entry { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string? FrameType { get; init; }
    public string? FrameBase64 { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SourceTruncated { get; init; }
    public required string Action { get; init; }
}

public sealed record BrowserPreviewReportResult(bool Accepted, long Sequence);

/// <summary>Desktop-only metadata. Never includes arbitrary URLs, form values or browser credentials.</summary>
public sealed record BrowserPreviewView
{
    public required Guid PreviewId { get; init; }
    public string Kind { get; init; } = "browser";
    public required Guid MembershipId { get; init; }
    public required Guid AgentId { get; init; }
    public required string AgentName { get; init; }
    public required Guid BranchId { get; init; }
    public required long Sequence { get; init; }
    public required string Title { get; init; }
    public required string Entry { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required string Action { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StreamCapable { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StreamConnected { get; init; }
}

/// <summary>Payload of a newer snapshot, visible only to the authenticated desktop.</summary>
public sealed record BrowserPreviewFrameView(BrowserPreviewView Preview, string? FrameType, string? FrameBase64)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceText { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SourceTruncated { get; init; }
}

public static class BrowserPreviewStreamQuality
{
    public const string Auto = "auto";
    public const string Sharp = "sharp";
    public const string Smooth = "smooth";

    public static bool IsValid(string? value) => value is Auto or Sharp or Smooth;
}

public sealed record BrowserPreviewStreamSettingsRequest
{
    public int Fps { get; init; } = BrowserPreviewStreamProtocol.DefaultFps;
    public int Height { get; init; } = BrowserPreviewStreamProtocol.DefaultHeight;
    public string Quality { get; init; } = BrowserPreviewStreamQuality.Auto;
}

public sealed record BrowserPreviewStreamSettings
{
    public int Revision { get; init; } = 1;
    public int Fps { get; init; } = BrowserPreviewStreamProtocol.DefaultFps;
    public int Height { get; init; } = BrowserPreviewStreamProtocol.DefaultHeight;
    public string Quality { get; init; } = BrowserPreviewStreamQuality.Auto;
}

public sealed record BrowserPreviewStreamActual
{
    public double Fps { get; init; } = BrowserPreviewStreamProtocol.DefaultFps;
    public int Width { get; init; } = BrowserPreviewStreamProtocol.WidthForHeight(BrowserPreviewStreamProtocol.DefaultHeight);
    public int Height { get; init; } = BrowserPreviewStreamProtocol.DefaultHeight;
    public string Quality { get; init; } = BrowserPreviewStreamQuality.Auto;
}

public sealed record BrowserPreviewStreamStats
{
    public double ActualFps { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string Quality { get; init; } = BrowserPreviewStreamQuality.Auto;
    public int JpegQuality { get; init; }
    public long Dropped { get; init; }
    public long BufferedBytes { get; init; }
}

public sealed record BrowserPreviewStreamState
{
    public bool Capable { get; init; }
    public bool Connected { get; init; }
    public int ViewerCount { get; init; }
    public BrowserPreviewStreamSettings Requested { get; init; } = new();
    public BrowserPreviewStreamActual? Applied { get; init; }
    public int AppliedRevision { get; init; }
    public BrowserPreviewStreamStats? Stats { get; init; }
}

public readonly record struct BrowserPreviewFrameHeader(
    byte Version,
    byte Encoding,
    byte Flags,
    byte Quality,
    uint FrameSequence,
    uint TimestampMs,
    ushort Width,
    ushort Height,
    uint Reserved = 0)
{
    public string? MediaType => Encoding switch
    {
        BrowserPreviewStreamProtocol.EncodingJpeg => "image/jpeg",
        BrowserPreviewStreamProtocol.EncodingPng => "image/png",
        _ => null
    };
}

/// <summary>Wire codec and bounds for 24-byte big-endian BPF1 live browser stream frames.</summary>
public static class BrowserPreviewStreamProtocol
{
    public const int ProtocolVersion = 1;
    public const int HeaderSize = 24;
    public const int MaxPayloadBytes = 768 * 1024;
    public const int MaxBinaryMessageBytes = HeaderSize + MaxPayloadBytes;
    public const int MaxControlMessageBytes = 16 * 1024;
    public const int MaxWidth = 1920;
    public const int MaxHeight = 1080;

    public const byte EncodingJpeg = 1;
    public const byte EncodingPng = 2;

    public const byte FlagActionKeyframe = 0x01;
    public const byte FlagSettingsApplied = 0x02;

    public const int DefaultFps = 15;
    public const int DefaultHeight = 720;

    public static readonly int[] AllowedFps = [5, 10, 15, 30];
    public static readonly int[] AllowedHeights = [720, 1080];

    public static bool IsValidFps(int fps) => fps is 5 or 10 or 15 or 30;
    public static bool IsValidHeight(int height) => height is 720 or 1080;
    public static int WidthForHeight(int height) => height == 1080 ? 1920 : 1280;

    public static byte EncodingForMediaType(string? mediaType) => mediaType switch
    {
        "image/jpeg" => EncodingJpeg,
        "image/png" => EncodingPng,
        _ => 0
    };

    public static bool TryValidateSettings(BrowserPreviewStreamSettingsRequest? request) =>
        request is not null &&
        IsValidFps(request.Fps) &&
        IsValidHeight(request.Height) &&
        BrowserPreviewStreamQuality.IsValid(request.Quality);

    public static bool TryParseFrame(ReadOnlySpan<byte> packet, out BrowserPreviewFrameHeader header, out ReadOnlySpan<byte> payload)
    {
        header = default;
        payload = default;
        if (packet.Length <= HeaderSize || packet.Length > MaxBinaryMessageBytes) return false;
        if (packet[0] != (byte)'B' || packet[1] != (byte)'P' || packet[2] != (byte)'F' || packet[3] != (byte)'1') return false;
        var version = packet[4];
        var encoding = packet[5];
        var flags = packet[6];
        var quality = packet[7];
        var frameSeq = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8, 4));
        var tsMs = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(12, 4));
        var width = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(16, 2));
        var height = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(18, 2));
        var reserved = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(20, 4));
        if (version != ProtocolVersion || encoding is not (EncodingJpeg or EncodingPng) ||
            width is < 1 or > MaxWidth || height is < 1 or > MaxHeight ||
            (encoding == EncodingJpeg && quality > 100) || (encoding == EncodingPng && quality != 0))
            return false;
        header = new BrowserPreviewFrameHeader(version, encoding, flags, quality, frameSeq, tsMs, width, height, reserved);
        payload = packet[HeaderSize..];
        return payload.Length is > 0 and <= MaxPayloadBytes;
    }

    public static void WriteHeader(Span<byte> destination, BrowserPreviewFrameHeader header)
    {
        if (destination.Length < HeaderSize) throw new ArgumentException("Destination buffer is too small.", nameof(destination));
        destination[0] = (byte)'B';
        destination[1] = (byte)'P';
        destination[2] = (byte)'F';
        destination[3] = (byte)'1';
        destination[4] = header.Version;
        destination[5] = header.Encoding;
        destination[6] = header.Flags;
        destination[7] = header.Quality;
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(8, 4), header.FrameSequence);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(12, 4), header.TimestampMs);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(16, 2), header.Width);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(18, 2), header.Height);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(20, 4), header.Reserved);
    }

    public static byte[] BuildPacket(BrowserPreviewFrameHeader header, ReadOnlySpan<byte> payload)
    {
        var packet = new byte[HeaderSize + payload.Length];
        WriteHeader(packet, header);
        payload.CopyTo(packet.AsSpan(HeaderSize));
        return packet;
    }
}

public sealed record BrowserPreviewStreamMessage(
    string Type,
    BrowserPreviewView? Preview = null,
    BrowserPreviewStreamState? Stream = null,
    BrowserPreviewStreamStats? Stats = null,
    BrowserPreviewFrameHeader FrameHeader = default,
    byte[]? FramePayload = null);

public interface IBrowserPreviewStreamConnection : IAsyncDisposable
{
    IAsyncEnumerable<BrowserPreviewStreamMessage> ReadAsync(CancellationToken cancellationToken = default);
    Task SendSettingsAsync(BrowserPreviewStreamSettingsRequest settings, CancellationToken cancellationToken = default);
    Task SetPausedAsync(bool paused, CancellationToken cancellationToken = default);
}
