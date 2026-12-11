using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using HarnessHub.Contracts.Serialization;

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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SiteOrigin { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? TabEpoch { get; init; }
    public required string Action { get; init; }
}

public sealed record BrowserPreviewReportResult(bool Accepted, long Sequence);

/// <summary>Desktop-only metadata. Never includes form values, query/fragment tokens, or browser credentials.</summary>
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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SiteOrigin { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required string Action { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StreamCapable { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StreamConnected { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ControlCapable { get; init; }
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
    public const string Original = "original";

    public static bool IsValid(string? value) => value is Auto or Sharp or Smooth or Original;
    public static bool IsLegacyValid(string? value) => value is Auto or Sharp or Smooth;
}

public static class BrowserPreviewControllers
{
    public const string Agent = "agent";
    public const string User = "user";

    public static bool IsValid(string? value) => value is Agent or User;
}

public static class BrowserPreviewControlActions
{
    public const string Acquire = "acquire";
    public const string Release = "release";

    public static bool IsValid(string? value) => value is Acquire or Release;
}

public static class BrowserPreviewInputEvents
{
    public const string MouseMove = "mouse_move";
    public const string MouseDown = "mouse_down";
    public const string MouseUp = "mouse_up";
    public const string Wheel = "wheel";
    public const string KeyDown = "key_down";
    public const string KeyUp = "key_up";
    public const string TextInput = "text_input";
    public const string ReleaseAll = "release_all";

    public static bool IsValid(string? value) => value is MouseMove or MouseDown or MouseUp or Wheel or KeyDown or KeyUp or TextInput or ReleaseAll;
}

public static class BrowserPreviewMouseButtons
{
    public const string Left = "left";
    public const string Middle = "middle";
    public const string Right = "right";

    public static bool IsValid(string? value) => value is Left or Middle or Right;
}

public sealed record BrowserPreviewControlState
{
    public string Controller { get; init; } = BrowserPreviewControllers.Agent;
    public string AppliedController { get; init; } = BrowserPreviewControllers.Agent;
    public int Revision { get; init; }
    public int AppliedRevision { get; init; }
    public bool OwnedBySelf { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }
}

public sealed record BrowserPreviewControlRejected
{
    public required string Reason { get; init; }
    public required BrowserPreviewControlState Control { get; init; }
}

public sealed record BrowserPreviewInputCommand
{
    public int ControlRevision { get; init; }
    public long InputSeq { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? TabId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? Epoch { get; init; }
    public required string Event { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? X { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Y { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ViewportWidth { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ViewportHeight { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Button { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ClickCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DeltaX { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DeltaY { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Repeat { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Modifiers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }

    public override string ToString() => $"BrowserPreviewInputCommand(event={Event}, seq={InputSeq}, rev={ControlRevision})";
}

public sealed record BrowserPreviewInputAck
{
    public int ControlRevision { get; init; }
    public long InputSeq { get; init; }
    public bool Accepted { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }
}

public sealed record BrowserPreviewTab(Guid TabId, string Title);

/// <summary>Receiver-authoritative current page, without cookies, query/fragment tokens or page contents.</summary>
public sealed record BrowserPreviewTabsState(uint Epoch, Guid ActiveTabId, IReadOnlyList<BrowserPreviewTab> Tabs,
    string SiteOrigin, string Entry)
{
    public string Type { get; init; } = "tabs_state";
}

public sealed record BrowserPreviewTabActionCommand(string Action, Guid TabId, uint Epoch, int ControlRevision)
{
    public string Type { get; init; } = "tab_action";
}

public sealed record BrowserPreviewTabActionAck(bool Accepted, uint Epoch)
{
    public string Type { get; init; } = "tab_action_ack";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }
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

public sealed record BrowserPreviewViewport(int Width, int Height);

public sealed record BrowserPreviewStreamActual
{
    public double Fps { get; init; } = BrowserPreviewStreamProtocol.DefaultFps;
    public int Width { get; init; } = BrowserPreviewStreamProtocol.WidthForHeight(BrowserPreviewStreamProtocol.DefaultHeight);
    public int Height { get; init; } = BrowserPreviewStreamProtocol.DefaultHeight;
    public string Quality { get; init; } = BrowserPreviewStreamQuality.Auto;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Encoding { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BrowserPreviewViewport? Viewport { get; init; }
}

public sealed record BrowserPreviewStreamStats
{
    public double ActualFps { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string Quality { get; init; } = BrowserPreviewStreamQuality.Auto;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Encoding { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BrowserPreviewViewport? Viewport { get; init; }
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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ControlCapable { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MaxFrameBytes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SupportedQualities { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BrowserPreviewControlState? Control { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DowngradeReason { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? EffectiveMaxFrameBytes { get; init; }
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
    public const int MaxLargePayloadBytes = 8 * 1024 * 1024;
    public const int MaxLargeBinaryMessageBytes = HeaderSize + MaxLargePayloadBytes;
    public const int MaxControlMessageBytes = 16 * 1024;
    public const int MaxWidth = 1920;
    public const int MaxHeight = 1080;
    public const int MaxInputTextChars = 2000;
    public const int MaxKeyChars = 32;

    public const byte EncodingJpeg = 1;
    public const byte EncodingPng = 2;

    public const byte FlagActionKeyframe = 0x01;
    public const byte FlagSettingsApplied = 0x02;

    public const int DefaultFps = 15;
    public const int DefaultHeight = 720;

    public const string CapabilityFrameStreamV1 = "frame-stream-v1";
    public const string CapabilitySettingsV1 = "settings-v1";
    public const string CapabilityControlV1 = "control-v1";
    public const string CapabilityQualityOriginalV1 = "quality-original-v1";
    public const string CapabilityLayoutViewportV1 = "layout-viewport-v1";
    public const string CapabilityNavigationNoticeV1 = "navigation-notice-v1";
    public const string CapabilityTabsV1 = "tabs-v1";
    public const int MaxTabs = 8;
    public const int MaxTabTitleChars = 160;
    public const int MaxLayoutViewportDimension = 4096;

    public static readonly int[] AllowedFps = [5, 10, 15, 30];
    public static readonly int[] AllowedHeights = [720, 1080];
    public static readonly string[] LegacyQualities =
    [
        BrowserPreviewStreamQuality.Auto,
        BrowserPreviewStreamQuality.Sharp,
        BrowserPreviewStreamQuality.Smooth
    ];
    public static readonly string[] InteractiveQualities =
    [
        BrowserPreviewStreamQuality.Auto,
        BrowserPreviewStreamQuality.Sharp,
        BrowserPreviewStreamQuality.Smooth,
        BrowserPreviewStreamQuality.Original
    ];

    public static bool IsValidFps(int fps) => fps is 5 or 10 or 15 or 30;
    public static bool IsValidHeight(int height) => height is 720 or 1080;
    public static int WidthForHeight(int height) => height == 1080 ? 1920 : 1280;
    public static bool IsValidEncoding(string? encoding) => encoding is null or "image/jpeg" or "image/png";
    public static bool IsValidModifier(string? modifier) => modifier is "Alt" or "Control" or "Meta" or "Shift";
    public static bool TryValidateViewport([NotNullWhen(true)] BrowserPreviewViewport? viewport) =>
        viewport is { Width: >= 1 and <= MaxLayoutViewportDimension, Height: >= 1 and <= MaxLayoutViewportDimension };

    public static byte EncodingForMediaType(string? mediaType) => mediaType switch
    {
        "image/jpeg" => EncodingJpeg,
        "image/png" => EncodingPng,
        _ => 0
    };

    public static bool TryValidateSettings([NotNullWhen(true)] BrowserPreviewStreamSettingsRequest? request) =>
        request is not null &&
        IsValidFps(request.Fps) &&
        IsValidHeight(request.Height) &&
        BrowserPreviewStreamQuality.IsValid(request.Quality);

    public static bool TryValidateInput([NotNullWhen(true)] BrowserPreviewInputCommand? input)
    {
        if (input is null || input.ControlRevision < 0 || input.InputSeq < 1 ||
            !BrowserPreviewInputEvents.IsValid(input.Event) || (input.TabId is null) != (input.Epoch is null) ||
            input.TabId == Guid.Empty || input.Epoch == 0)
            return false;

        if (input.Modifiers is { } modifiers)
        {
            if (modifiers.Count > 4) return false;
            foreach (var modifier in modifiers)
            {
                if (!IsValidModifier(modifier)) return false;
            }
        }

        if ((input.ViewportWidth is null) != (input.ViewportHeight is null)) return false;
        if (input.ViewportWidth is { } vw && (vw < 1 || vw > MaxWidth)) return false;
        if (input.ViewportHeight is { } vh && (vh < 1 || vh > MaxHeight)) return false;

        static bool ValidCoord(double? x, double? y) =>
            x is { } xv && double.IsFinite(xv) && xv >= 0 && xv <= MaxWidth &&
            y is { } yv && double.IsFinite(yv) && yv >= 0 && yv <= MaxHeight;

        return input.Event switch
        {
            BrowserPreviewInputEvents.MouseMove => ValidCoord(input.X, input.Y),
            BrowserPreviewInputEvents.MouseDown or BrowserPreviewInputEvents.MouseUp =>
                ValidCoord(input.X, input.Y) &&
                BrowserPreviewMouseButtons.IsValid(input.Button) &&
                input.ClickCount is null or (>= 1 and <= 3),
            BrowserPreviewInputEvents.Wheel =>
                ValidCoord(input.X, input.Y) &&
                (input.DeltaX is not null || input.DeltaY is not null) &&
                (input.DeltaX is null || (double.IsFinite(input.DeltaX.Value) && input.DeltaX.Value is >= -2000 and <= 2000)) &&
                (input.DeltaY is null || (double.IsFinite(input.DeltaY.Value) && input.DeltaY.Value is >= -2000 and <= 2000)),
            BrowserPreviewInputEvents.KeyDown or BrowserPreviewInputEvents.KeyUp =>
                !string.IsNullOrEmpty(input.Key) &&
                input.Key.Length <= MaxKeyChars &&
                !input.Key.Any(char.IsControl) &&
                (input.Code is null || (input.Code.Length is >= 1 and <= MaxKeyChars &&
                    input.Code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))),
            BrowserPreviewInputEvents.TextInput =>
                !string.IsNullOrEmpty(input.Text) &&
                input.Text.Length <= MaxInputTextChars &&
                !input.Text.Contains('\0', StringComparison.Ordinal),
            BrowserPreviewInputEvents.ReleaseAll => true,
            _ => false
        };
    }

    public static bool TryValidateTabAction([NotNullWhen(true)] BrowserPreviewTabActionCommand? command) =>
        command is { Type: "tab_action", Action: "select" or "close", Epoch: > 0, ControlRevision: >= 0 } && command.TabId != Guid.Empty;

    public static bool TryValidateTabsState([NotNullWhen(true)] BrowserPreviewTabsState? state) =>
        state is { Type: "tabs_state", Epoch: > 0, Tabs.Count: >= 1 and <= MaxTabs } && state.ActiveTabId != Guid.Empty &&
        state.Tabs.All(tab => tab is not null && tab.TabId != Guid.Empty && !string.IsNullOrWhiteSpace(tab.Title) &&
            tab.Title.Length <= MaxTabTitleChars && !tab.Title.Any(char.IsControl)) &&
        state.Tabs.Select(tab => tab.TabId).Distinct().Count() == state.Tabs.Count &&
        state.Tabs.Any(tab => tab.TabId == state.ActiveTabId) &&
        !string.IsNullOrWhiteSpace(state.SiteOrigin) && !string.IsNullOrWhiteSpace(state.Entry);

    // Preserve the existing input envelope for old peers; page identity is present only
    // when a tabs-v1 state was actually observed and the input was bound to that page.
    public static string SerializeInput(BrowserPreviewInputCommand input)
    {
        var json = JsonSerializer.SerializeToNode(new
        {
            type = "input", control_revision = input.ControlRevision, input_seq = input.InputSeq,
            @event = input.Event, x = input.X, y = input.Y, viewport_width = input.ViewportWidth,
            viewport_height = input.ViewportHeight, button = input.Button, click_count = input.ClickCount,
            delta_x = input.DeltaX, delta_y = input.DeltaY, key = input.Key, code = input.Code,
            repeat = input.Repeat, modifiers = input.Modifiers, text = input.Text
        }, HarnessJson.Options)!.AsObject();
        if (input.TabId is { } tabId && input.Epoch is { } epoch)
        {
            json["tab_id"] = tabId;
            json["epoch"] = epoch;
        }
        return json.ToJsonString(HarnessJson.Options);
    }

    public static bool TryParseFrame(ReadOnlySpan<byte> packet, out BrowserPreviewFrameHeader header, out ReadOnlySpan<byte> payload) =>
        TryParseFrame(packet, MaxPayloadBytes, out header, out payload);

    public static bool TryParseFrame(ReadOnlySpan<byte> packet, int maxPayloadBytes, out BrowserPreviewFrameHeader header, out ReadOnlySpan<byte> payload)
    {
        header = default;
        payload = default;
        if (maxPayloadBytes < MaxPayloadBytes || maxPayloadBytes > MaxLargePayloadBytes) return false;
        var maxPacketBytes = HeaderSize + maxPayloadBytes;
        if (packet.Length <= HeaderSize || packet.Length > maxPacketBytes) return false;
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
        return payload.Length > 0 && payload.Length <= maxPayloadBytes;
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
    byte[]? FramePayload = null,
    BrowserPreviewControlState? Control = null,
    BrowserPreviewControlRejected? ControlRejected = null,
    BrowserPreviewInputAck? InputAck = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? NavigationNotice = null,
    BrowserPreviewTabsState? TabsState = null,
    BrowserPreviewTabActionAck? TabActionAck = null);

public interface IBrowserPreviewStreamConnection : IAsyncDisposable
{
    IAsyncEnumerable<BrowserPreviewStreamMessage> ReadAsync(CancellationToken cancellationToken = default);
    Task SendSettingsAsync(BrowserPreviewStreamSettingsRequest settings, CancellationToken cancellationToken = default);
    Task SetPausedAsync(bool paused, CancellationToken cancellationToken = default);
    Task SendControlAsync(string action, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task SendInputAsync(BrowserPreviewInputCommand input, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task SendTabActionAsync(BrowserPreviewTabActionCommand command, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Browser preview tabs are not supported by this connection.");
}

public static class BrowserSiteLimits
{
    public const int MaxSites = 16;
    public const int MaxResourceOriginsPerSite = 32;
    public const int MaxOriginLength = 255;
}

public sealed record BrowserSiteAuthorization
{
    [JsonPropertyName("origin")]
    public required string Origin { get; init; }

    [JsonPropertyName("resource_origins")]
    public IReadOnlyList<string> ResourceOrigins { get; init; } = Array.Empty<string>();
}

public sealed record BrowserSiteAuthorizationSetView
{
    [JsonPropertyName("project_id")]
    public required Guid ProjectId { get; init; }

    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("branch_id")]
    public required Guid BranchId { get; init; }

    [JsonPropertyName("revision")]
    public long Revision { get; init; }

    [JsonPropertyName("sites")]
    public IReadOnlyList<BrowserSiteAuthorization> Sites { get; init; } = Array.Empty<BrowserSiteAuthorization>();
}

public sealed record SetBrowserSitesCommand
{
    [JsonPropertyName("membership_id")]
    public required Guid MembershipId { get; init; }

    [JsonPropertyName("branch_id")]
    public Guid? BranchId { get; init; }

    [JsonPropertyName("expected_revision")]
    public required long ExpectedRevision { get; init; }

    [JsonPropertyName("sites")]
    public IReadOnlyList<BrowserSiteAuthorization> Sites { get; init; } = Array.Empty<BrowserSiteAuthorization>();
}
