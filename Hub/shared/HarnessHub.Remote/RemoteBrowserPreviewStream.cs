using System.Buffers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Remote;

/// <summary>Desktop WebSocket client for low-latency Browser Use binary frame streaming and settings control.</summary>
internal sealed class RemoteBrowserPreviewStream(WebSocket socket) : IBrowserPreviewStreamConnection
{
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private bool disposed;

    public async IAsyncEnumerable<BrowserPreviewStreamMessage> ReadAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var chunk = ArrayPool<byte>.Shared.Rent(32 * 1024);
        using var buffer = new MemoryStream();
        try
        {
            while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                buffer.SetLength(0);
                WebSocketMessageType messageType;
                while (true)
                {
                    var result = await socket.ReceiveAsync(chunk.AsMemory(), cancellationToken);
                    if (result.MessageType == WebSocketMessageType.Close) yield break;
                    var limit = result.MessageType == WebSocketMessageType.Binary
                        ? BrowserPreviewStreamProtocol.MaxBinaryMessageBytes
                        : BrowserPreviewStreamProtocol.MaxControlMessageBytes;
                    if (buffer.Length + result.Count > limit)
                        throw new InvalidDataException("Browser preview stream message exceeds bounded limit.");
                    if (result.Count > 0) buffer.Write(chunk, 0, result.Count);
                    messageType = result.MessageType;
                    if (result.EndOfMessage) break;
                }

                if (messageType == WebSocketMessageType.Binary)
                {
                    var packet = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
                    if (!BrowserPreviewStreamProtocol.TryParseFrame(packet, out var header, out var payload))
                        continue;
                    yield return new BrowserPreviewStreamMessage("frame", FrameHeader: header, FramePayload: payload.ToArray());
                }
                else if (messageType == WebSocketMessageType.Text)
                {
                    var message = ParseControl(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
                    if (message is null) continue;
                    yield return message;
                    if (message.Type == "closed") yield break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    public Task SendSettingsAsync(BrowserPreviewStreamSettingsRequest settings, CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(new
        {
            type = "settings",
            fps = settings.Fps,
            height = settings.Height,
            quality = settings.Quality
        }, HarnessJson.Options);
        return SendTextAsync(json, cancellationToken);
    }

    public Task SetPausedAsync(bool paused, CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(new { type = "pause", paused }, HarnessJson.Options);
        return SendTextAsync(json, cancellationToken);
    }

    private async Task SendTextAsync(string json, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var bytes = Encoding.UTF8.GetBytes(json);
        await sendGate.WaitAsync(cancellationToken);
        try
        {
            if (disposed || socket.State != WebSocketState.Open) return;
            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
        }
        finally
        {
            sendGate.Release();
        }
    }

    private static BrowserPreviewStreamMessage? ParseControl(ReadOnlySpan<byte> utf8)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8.ToArray());
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("type", out var typeProp) ||
                typeProp.ValueKind != JsonValueKind.String)
                return null;
            var type = typeProp.GetString();
            return type switch
            {
                "state" => new BrowserPreviewStreamMessage(
                    "state",
                    Preview: doc.RootElement.TryGetProperty("preview", out var p)
                        ? p.Deserialize<BrowserPreviewView>(HarnessJson.Options)
                        : null,
                    Stream: doc.RootElement.TryGetProperty("stream", out var s)
                        ? s.Deserialize<BrowserPreviewStreamState>(HarnessJson.Options)
                        : null),
                "stats" => new BrowserPreviewStreamMessage(
                    "stats",
                    Stats: doc.RootElement.TryGetProperty("stats", out var st)
                        ? st.Deserialize<BrowserPreviewStreamStats>(HarnessJson.Options)
                        : doc.RootElement.Deserialize<BrowserPreviewStreamStats>(HarnessJson.Options)),
                "closed" => new BrowserPreviewStreamMessage("closed"),
                _ => null
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", timeout.Token);
            }
        }
        catch { }
        finally
        {
            socket.Dispose();
            sendGate.Dispose();
        }
    }
}
