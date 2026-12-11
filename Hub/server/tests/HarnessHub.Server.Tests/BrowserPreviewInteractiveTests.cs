using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Events;
using HarnessHub.Application.Security;
using HarnessHub.Application.Services;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using HarnessHub.Remote;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>
/// Interactive takeover, input forwarding/receipts, lossless original quality negotiation,
/// bounded large frames, external site entries, and backward compatibility with legacy 768 KiB receivers/clients.
/// </summary>
public sealed class BrowserPreviewInteractiveTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private const string SmallPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAIAAAADCAYAAAC56t6BAAAAFUlEQVR4nGOUrwz4z8DAwMAEIlAYAC3MAe126dg+AAAAAElFTkSuQmCC";
    private const string SmallJpegBase64 = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDABQODxIPDRQSEBIXFRQYHjIhHhwcHj0sLiQySUBMS0dARkVQWnNiUFVtVkVGZIhlbXd7gYKBTmCNl4x9lnN+gXz/2wBDARUXFx4aHjshITt8U0ZTfHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHx8fHz/wAARCAADAAIDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwDPoooqTzz/2Q==";

    private IAdminService Admin => fixture.GetService<IAdminService>();
    private IQueryService Queries => fixture.GetService<IQueryService>();

    [Fact]
    public void Contract_protocol_validates_large_png_bounds_and_input_commands()
    {
        var largePng = BuildSyntheticPng(1920, 1080, 900 * 1024);
        Assert.True(largePng.Length > BrowserPreviewStreamProtocol.MaxPayloadBytes);
        Assert.True(largePng.Length <= BrowserPreviewStreamProtocol.MaxLargePayloadBytes);

        var pngHeader = new BrowserPreviewFrameHeader(
            BrowserPreviewStreamProtocol.ProtocolVersion,
            BrowserPreviewStreamProtocol.EncodingPng,
            BrowserPreviewStreamProtocol.FlagSettingsApplied,
            0,
            1,
            100,
            1920,
            1080);
        var packet = BrowserPreviewStreamProtocol.BuildPacket(pngHeader, largePng);

        // Default 768 KiB parser rejects >768 KiB frames; negotiated parser up to 8 MiB accepts it.
        Assert.False(BrowserPreviewStreamProtocol.TryParseFrame(packet, out _, out _));
        Assert.True(BrowserPreviewStreamProtocol.TryParseFrame(packet, BrowserPreviewStreamProtocol.MaxLargePayloadBytes, out var parsed, out var payload));
        Assert.Equal(BrowserPreviewStreamProtocol.EncodingPng, parsed.Encoding);
        Assert.Equal(0, parsed.Quality);
        Assert.Equal(largePng.Length, payload.Length);

        // Bounds outside [768 KiB, 8 MiB] are rejected.
        Assert.False(BrowserPreviewStreamProtocol.TryParseFrame(packet, BrowserPreviewStreamProtocol.MaxPayloadBytes - 1, out _, out _));
        Assert.False(BrowserPreviewStreamProtocol.TryParseFrame(packet, BrowserPreviewStreamProtocol.MaxLargePayloadBytes + 1, out _, out _));

        // Input validation matrix.
        Assert.True(BrowserPreviewStreamProtocol.TryValidateInput(new BrowserPreviewInputCommand
        {
            ControlRevision = 1, InputSeq = 1, Event = BrowserPreviewInputEvents.MouseDown,
            X = 100.5, Y = 200.25, ViewportWidth = 1280, ViewportHeight = 720,
            Button = BrowserPreviewMouseButtons.Left, ClickCount = 1, Modifiers = ["Shift"]
        }));
        Assert.True(BrowserPreviewStreamProtocol.TryValidateInput(new BrowserPreviewInputCommand
        {
            ControlRevision = 1, InputSeq = 2, Event = BrowserPreviewInputEvents.TextInput,
            Text = "中文输入验证"
        }));
        Assert.True(BrowserPreviewStreamProtocol.TryValidateInput(new BrowserPreviewInputCommand
        {
            ControlRevision = 1, InputSeq = 3, Event = BrowserPreviewInputEvents.ReleaseAll
        }));

        // Redacted ToString never leaks typed text or key names.
        var textCmd = new BrowserPreviewInputCommand
        {
            ControlRevision = 1, InputSeq = 4, Event = BrowserPreviewInputEvents.TextInput, Text = "SecretPassword123"
        };
        Assert.DoesNotContain("SecretPassword123", textCmd.ToString(), StringComparison.Ordinal);

        Assert.False(BrowserPreviewStreamProtocol.TryValidateInput(new BrowserPreviewInputCommand
        {
            ControlRevision = 1, InputSeq = 0, Event = BrowserPreviewInputEvents.ReleaseAll
        }));
        Assert.False(BrowserPreviewStreamProtocol.TryValidateInput(new BrowserPreviewInputCommand
        {
            ControlRevision = 1, InputSeq = 5, Event = BrowserPreviewInputEvents.MouseDown,
            X = -1, Y = 10, Button = BrowserPreviewMouseButtons.Left
        }));
        Assert.False(BrowserPreviewStreamProtocol.TryValidateInput(new BrowserPreviewInputCommand
        {
            ControlRevision = 1, InputSeq = 6, Event = BrowserPreviewInputEvents.TextInput,
            Text = "bad\0text"
        }));
        Assert.False(BrowserPreviewStreamProtocol.TryValidateInput(new BrowserPreviewInputCommand
        {
            ControlRevision = 1, InputSeq = 7, Event = BrowserPreviewInputEvents.KeyDown,
            Key = "\n"
        }));
        Assert.False(BrowserPreviewStreamProtocol.TryValidateInput(new BrowserPreviewInputCommand
        {
            ControlRevision = 1, InputSeq = 8, Event = BrowserPreviewInputEvents.Wheel,
            X = 10, Y = 10, DeltaX = 2500, DeltaY = 0
        }));
    }

    [Fact]
    public async Task Interactive_capability_is_opt_in_and_strips_fields_for_legacy_callers()
    {
        using var route = await RouteAsync();
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverBrowserInteractive);

        // /api/v1/meta without header omits receiver_browser_interactive.
        using (var oldApiMeta = await fixture.Client.GetAsync("/api/v1/meta"))
        using (var oldApiDoc = JsonDocument.Parse(await oldApiMeta.Content.ReadAsStringAsync()))
            Assert.False(oldApiDoc.RootElement.GetProperty("data").GetProperty("entries").TryGetProperty("receiver_browser_interactive", out _));

        using (var newApiMetaReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/meta"))
        {
            newApiMetaReq.Headers.Add(DesktopProtocol.BrowserPreviewsHeader, DesktopProtocol.Version);
            newApiMetaReq.Headers.Add(DesktopProtocol.BrowserPreviewStreamHeader, DesktopProtocol.Version);
            newApiMetaReq.Headers.Add(DesktopProtocol.BrowserPreviewInteractiveHeader, DesktopProtocol.Version);
            using var newApiMetaRes = await fixture.Client.SendAsync(newApiMetaReq);
            using var newApiDoc = JsonDocument.Parse(await newApiMetaRes.Content.ReadAsStringAsync());
            Assert.True(newApiDoc.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_browser_interactive").GetBoolean());
        }

        // /desktop/v1/connection without header omits receiver_browser_interactive.
        using (var legacyConnReq = DesktopRequest(HttpMethod.Get, DesktopProtocol.Path + "/connection", includeInteractive: false))
        using (var legacyConnRes = await fixture.Client.SendAsync(legacyConnReq))
        using (var legacyConnDoc = JsonDocument.Parse(await legacyConnRes.Content.ReadAsStringAsync()))
            Assert.False(legacyConnDoc.RootElement.GetProperty("meta").GetProperty("entries").TryGetProperty("receiver_browser_interactive", out _));

        // Report external site and attach interactive receiver with original quality selected.
        var openExternal = OpenExternal(route, "https://accounts.example.com/login");
        Assert.True((await ReportAsync(route, openExternal)).Accepted);
        using var receiverWs = await ConnectReceiverStreamAsync(route);
        await SendHelloAsync(receiverWs, route, openExternal.PreviewId,
            [BrowserPreviewStreamProtocol.CapabilityFrameStreamV1, BrowserPreviewStreamProtocol.CapabilitySettingsV1,
             BrowserPreviewStreamProtocol.CapabilityControlV1, BrowserPreviewStreamProtocol.CapabilityQualityOriginalV1],
            BrowserPreviewStreamProtocol.MaxLargePayloadBytes);
        _ = await ReceiveTextWsAsync(receiverWs); // welcome

        using var desktopClient = fixture.App.GetTestClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        { ServerUrl = "http://localhost", AccessToken = ServerTestFixture.DesktopToken }, desktopClient);
        var desktop = remote.Create<IAdminService>();
        Assert.True((await remote.ProbeAsync()).Meta.Entries.ReceiverBrowserInteractive);

        var updatedState = await desktop.UpdateBrowserPreviewStreamSettingsAsync(route.ProjectId, route.BranchId, openExternal.PreviewId,
            new BrowserPreviewStreamSettingsRequest { Fps = 15, Height = 1080, Quality = BrowserPreviewStreamQuality.Original });
        Assert.NotNull(updatedState);
        Assert.True(updatedState.ControlCapable);
        Assert.Equal(BrowserPreviewStreamQuality.Original, updatedState.Requested.Quality);
        Assert.Equal(BrowserPreviewStreamProtocol.MaxLargePayloadBytes, updatedState.MaxFrameBytes);
        _ = await ReceiveTextWsAsync(receiverWs); // settings

        var modernList = await desktop.ListBrowserPreviewsAsync(route.ProjectId, route.BranchId);
        var modernView = Assert.Single(modernList);
        Assert.Equal("https://accounts.example.com", modernView.SiteOrigin);
        Assert.True(modernView.ControlCapable);

        // Legacy RPC without X-HarnessHub-Browser-Interactive strips site_origin, control_capable, and clamps original -> sharp.
        var listMethod = typeof(IAdminService).GetMethod(nameof(IAdminService.ListBrowserPreviewsAsync))!;
        using (var legacyListReq = DesktopRequest(HttpMethod.Post, DesktopProtocol.Path + "/rpc/admin", includeInteractive: false))
        {
            legacyListReq.Content = JsonContent.Create(new DesktopCall
            {
                Method = DesktopProtocol.MethodKey(listMethod),
                Arguments = [JsonSerializer.SerializeToElement(route.ProjectId), JsonSerializer.SerializeToElement(route.BranchId)]
            }, options: HarnessJson.Options);
            using var legacyListRes = await fixture.Client.SendAsync(legacyListReq);
            Assert.True(legacyListRes.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await legacyListRes.Content.ReadAsStringAsync());
            var item = Assert.Single(doc.RootElement.EnumerateArray());
            Assert.False(item.TryGetProperty("site_origin", out _));
            Assert.False(item.TryGetProperty("control_capable", out _));
        }

        var settingsMethod = typeof(IAdminService).GetMethod(nameof(IAdminService.UpdateBrowserPreviewStreamSettingsAsync))!;
        using (var legacySettingsReq = DesktopRequest(HttpMethod.Post, DesktopProtocol.Path + "/rpc/admin", includeInteractive: false))
        {
            legacySettingsReq.Content = JsonContent.Create(new DesktopCall
            {
                Method = DesktopProtocol.MethodKey(settingsMethod),
                Arguments =
                [
                    JsonSerializer.SerializeToElement(route.ProjectId),
                    JsonSerializer.SerializeToElement(route.BranchId),
                    JsonSerializer.SerializeToElement(openExternal.PreviewId),
                    JsonSerializer.SerializeToElement(new BrowserPreviewStreamSettingsRequest { Fps = 15, Height = 720, Quality = BrowserPreviewStreamQuality.Sharp }, HarnessJson.Options)
                ]
            }, options: HarnessJson.Options);
            using var legacySettingsRes = await fixture.Client.SendAsync(legacySettingsReq);
            Assert.True(legacySettingsRes.IsSuccessStatusCode);
            using var doc = JsonDocument.Parse(await legacySettingsRes.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.TryGetProperty("control_capable", out _));
            Assert.False(doc.RootElement.TryGetProperty("max_frame_bytes", out _));
            Assert.False(doc.RootElement.TryGetProperty("supported_qualities", out _));
            Assert.False(doc.RootElement.TryGetProperty("control", out _));
        }
    }

    [Fact]
    public async Task External_site_entries_validate_origins_actions_and_reject_unsafe_urls_or_drafts()
    {
        using var route = await RouteAsync();

        // Reject unsafe or mismatched entries.
        var badReports = new[]
        {
            OpenExternal(route, "https://accounts.example.com/login?code=secret"),
            OpenExternal(route, "https://accounts.example.com/login#token=secret"),
            OpenExternal(route, "https://user:pass@accounts.example.com/login"),
            OpenExternal(route, "file:///C:/Windows/System32/cmd.exe"),
            OpenExternal(route, "javascript:alert(1)"),
            OpenExternal(route, "http://accounts.example.com/login"), // non-loopback HTTP denied
            OpenExternal(route, "https://preview-123.harnesshub.invalid/index.html"),
            OpenExternal(route, "https://accounts.example.com/login") with { SiteOrigin = "https://other.example.com" },
            OpenLocal(route) with { SiteOrigin = "https://accounts.example.com" },
            OpenExternal(route, "https://accounts.example.com/login") with { Kind = "web-draft", Width = null, Height = null, FrameType = null, FrameBase64 = null, SourceText = "<main>draft</main>" }
        };
        foreach (var bad in badReports)
        {
            using var res = await RawAsync(route, bad);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
        }

        // Loopback HTTP is rejected by default (AllowLoopbackBrowserOrigins == false); explicit HTTPS origins normalize cleanly.
        using (var loopbackDefault = await RawAsync(route, OpenExternal(route, "http://127.0.0.1:4567/login")))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, loopbackDefault.StatusCode);
        using (var localhostDefault = await RawAsync(route, OpenExternal(route, "http://localhost:8080/login")))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, localhostDefault.StatusCode);

        var httpsEntry = OpenExternal(route, "https://Accounts.Example.COM:443/signin") with
        {
            SiteOrigin = "https://accounts.example.com"
        };
        Assert.True((await ReportAsync(route, httpsEntry)).Accepted);

        using var desktopWs = await ConnectDesktopStreamAsync(route, httpsEntry.PreviewId, includeInteractive: true);
        using var initState = JsonDocument.Parse(await ReceiveTextWsAsync(desktopWs));
        Assert.Equal("https://accounts.example.com", initState.RootElement.GetProperty("preview").GetProperty("site_origin").GetString());
        _ = await ReceiveBinaryWsAsync(desktopWs);

        // Redirect navigation updates Entry & SiteOrigin and notifies Desktop observer.
        var redirected = httpsEntry with
        {
            Sequence = 2,
            Action = "navigate",
            Entry = "https://auth.example.com:8443/oauth/authorize",
            SiteOrigin = "https://auth.example.com:8443"
        };
        Assert.True((await ReportAsync(route, redirected)).Accepted);
        using var navState = JsonDocument.Parse(await ReceiveTextWsAsync(desktopWs));
        Assert.Equal("navigate", navState.RootElement.GetProperty("preview").GetProperty("action").GetString());
        Assert.Equal("https://auth.example.com:8443", navState.RootElement.GetProperty("preview").GetProperty("site_origin").GetString());
        _ = await ReceiveBinaryWsAsync(desktopWs);

        foreach (var action in new[] { "back", "forward", "hover", "type", "press", "select", "drag", "wait", "control_acquired", "control_released" })
        {
            httpsEntry = redirected with { Sequence = redirected.Sequence + 1, Action = action };
            redirected = httpsEntry;
            Assert.True((await ReportAsync(route, httpsEntry)).Accepted);
        }
    }

    [Fact]
    public async Task Original_png_large_frames_and_legacy_768kib_receiver_and_desktop_compatibility()
    {
        using var route = await RouteAsync();

        // 1) Legacy 768 KiB Receiver: cannot enable original quality or control, rejects >768 KiB frame.
        var legacyOpen = OpenLocal(route);
        Assert.True((await ReportAsync(route, legacyOpen)).Accepted);
        using (var legacyReceiver = await ConnectReceiverStreamAsync(route))
        {
            await SendHelloAsync(legacyReceiver, route, legacyOpen.PreviewId,
                [BrowserPreviewStreamProtocol.CapabilityFrameStreamV1, BrowserPreviewStreamProtocol.CapabilitySettingsV1],
                maxFrameBytes: null);
            using var welcome = JsonDocument.Parse(await ReceiveTextWsAsync(legacyReceiver));
            Assert.Equal(BrowserPreviewStreamProtocol.MaxPayloadBytes, welcome.RootElement.GetProperty("max_frame_bytes").GetInt32());

            var ex = await Assert.ThrowsAnyAsync<HarnessHubBusinessException>(() =>
                Admin.UpdateBrowserPreviewStreamSettingsAsync(route.ProjectId, route.BranchId, legacyOpen.PreviewId,
                    new BrowserPreviewStreamSettingsRequest { Fps = 15, Height = 720, Quality = BrowserPreviewStreamQuality.Original }));
            Assert.Equal(BusinessErrorCodes.UnsupportedCapability, ex.Code);

            using var modernDesktop = await ConnectDesktopStreamAsync(route, legacyOpen.PreviewId, includeInteractive: true);
            _ = await ReceiveTextWsAsync(legacyReceiver); // viewers=1
            using var state = JsonDocument.Parse(await ReceiveTextWsAsync(modernDesktop));
            var legacyReceiverStreamElem = state.RootElement.GetProperty("stream");
            Assert.False(legacyReceiverStreamElem.TryGetProperty("control_capable", out var capProp) && capProp.GetBoolean());
            Assert.False(legacyReceiverStreamElem.Deserialize<BrowserPreviewStreamState>(HarnessJson.Options)!.ControlCapable);
            Assert.Equal(BrowserPreviewStreamProtocol.MaxPayloadBytes, legacyReceiverStreamElem.GetProperty("max_frame_bytes").GetInt32());
            Assert.Equal(["auto", "sharp", "smooth"], legacyReceiverStreamElem.GetProperty("supported_qualities")
                .EnumerateArray().Select(e => e.GetString()!).ToArray());
            _ = await ReceiveBinaryWsAsync(modernDesktop);

            // WS request for original on legacy Receiver emits error and keeps old settings.
            await SendTextWsAsync(modernDesktop, """{"type":"settings","fps":15,"height":720,"quality":"original"}""");
            using var errDoc = JsonDocument.Parse(await ReceiveTextWsAsync(modernDesktop));
            Assert.Equal("error", errDoc.RootElement.GetProperty("type").GetString());
            Assert.Equal(BusinessErrorCodes.UnsupportedCapability, errDoc.RootElement.GetProperty("code").GetString());

            // Legacy Receiver sending >768 KiB binary packet gets MessageTooBig close.
            var oversizedLegacy = new byte[BrowserPreviewStreamProtocol.MaxBinaryMessageBytes + 1];
            await legacyReceiver.SendAsync(oversizedLegacy, WebSocketMessageType.Binary, true, CancellationToken.None);
            var closeBuf = new byte[128];
            var closeRes = await legacyReceiver.ReceiveAsync(closeBuf, CancellationToken.None);
            Assert.Equal(WebSocketMessageType.Close, closeRes.MessageType);
            Assert.Equal(WebSocketCloseStatus.MessageTooBig, closeRes.CloseStatus);
        }
        Assert.True((await ReportAsync(route, Close(legacyOpen, 2))).Accepted);

        // 2) Interactive Receiver supporting original PNG + mixed Interactive/Legacy Desktop subscribers.
        var external = OpenExternal(route, "https://app.example.com/login");
        Assert.True((await ReportAsync(route, external)).Accepted);
        using var receiverWs = await ConnectReceiverStreamAsync(route);
        // Receiver asks for 32 MiB -> Hub clamps negotiated max_frame_bytes to 8 MiB ceiling.
        await SendHelloAsync(receiverWs, route, external.PreviewId,
            [BrowserPreviewStreamProtocol.CapabilityFrameStreamV1, BrowserPreviewStreamProtocol.CapabilitySettingsV1,
             BrowserPreviewStreamProtocol.CapabilityControlV1, BrowserPreviewStreamProtocol.CapabilityQualityOriginalV1],
            maxFrameBytes: 32 * 1024 * 1024);
        using var welcomeDoc = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal(BrowserPreviewStreamProtocol.MaxLargePayloadBytes, welcomeDoc.RootElement.GetProperty("max_frame_bytes").GetInt32());

        using var interactiveDesktop = await ConnectDesktopStreamAsync(route, external.PreviewId, includeInteractive: true);
        _ = await ReceiveTextWsAsync(receiverWs); // viewers=1
        _ = await ReceiveTextWsAsync(interactiveDesktop); // state
        _ = await ReceiveBinaryWsAsync(interactiveDesktop); // initial frame

        // Interactive user requests 1080p original quality before any legacy viewer connects.
        await SendTextWsAsync(interactiveDesktop, """{"type":"settings","fps":15,"height":1080,"quality":"original"}""");
        using var origSettings = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal("original", origSettings.RootElement.GetProperty("quality").GetString());
        Assert.Equal(1080, origSettings.RootElement.GetProperty("height").GetInt32());
        Assert.Equal(BrowserPreviewStreamProtocol.MaxLargePayloadBytes, origSettings.RootElement.GetProperty("max_frame_bytes").GetInt32());

        using var interactiveOrigState = JsonDocument.Parse(await ReceiveTextWsAsync(interactiveDesktop));
        Assert.False(interactiveOrigState.RootElement.GetProperty("stream").TryGetProperty("downgrade_reason", out _));
        Assert.Equal(BrowserPreviewStreamProtocol.MaxLargePayloadBytes,
            interactiveOrigState.RootElement.GetProperty("stream").GetProperty("effective_max_frame_bytes").GetInt32());

        await SendTextWsAsync(receiverWs, """{"type":"applied","revision":2,"actual":{"fps":14.8,"width":1920,"height":1080,"quality":"original","encoding":"image/png"}}""");
        using var interactiveApplied = JsonDocument.Parse(await ReceiveTextWsAsync(interactiveDesktop));
        Assert.Equal("image/png", interactiveApplied.RootElement.GetProperty("stream").GetProperty("applied").GetProperty("encoding").GetString());

        // Interactive desktop receives >768 KiB lossless PNG frame.
        var largePng = BuildSyntheticPng(1920, 1080, 850 * 1024);
        var largePacket = BrowserPreviewStreamProtocol.BuildPacket(
            new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingPng, BrowserPreviewStreamProtocol.FlagSettingsApplied, 0, 1, 200, 1920, 1080),
            largePng);
        await receiverWs.SendAsync(largePacket, WebSocketMessageType.Binary, true, CancellationToken.None);

        byte[]? receivedLarge = null;
        JsonDocument? dimChangedInteractive = null;
        for (var i = 0; i < 4 && (receivedLarge is null || dimChangedInteractive is null); i++)
        {
            var (msgType, data) = await ReceiveWsMessageAsync(interactiveDesktop);
            if (msgType == WebSocketMessageType.Binary)
            {
                receivedLarge = data;
            }
            else if (msgType == WebSocketMessageType.Text)
            {
                var doc = JsonDocument.Parse(data);
                if (doc.RootElement.GetProperty("type").GetString() == "state" &&
                    doc.RootElement.GetProperty("preview").GetProperty("width").GetInt32() == 1920)
                {
                    dimChangedInteractive?.Dispose();
                    dimChangedInteractive = doc;
                }
                else
                {
                    doc.Dispose();
                }
            }
        }
        Assert.NotNull(dimChangedInteractive);
        Assert.True(dimChangedInteractive!.RootElement.GetProperty("stream").GetProperty("connected").GetBoolean());
        dimChangedInteractive.Dispose();
        Assert.NotNull(receivedLarge);
        Assert.True(BrowserPreviewStreamProtocol.TryParseFrame(receivedLarge!, BrowserPreviewStreamProtocol.MaxLargePayloadBytes, out var largeHdr, out var largePayload));
        Assert.Equal(BrowserPreviewStreamProtocol.EncodingPng, largeHdr.Encoding);
        Assert.Equal(0, largeHdr.Quality);
        Assert.Equal(largePng.Length, largePayload.Length);

        // Legacy WS desktop joins: Scheme A automatically downgrades Receiver to sharp + 768 KiB cap while preserving requested="original".
        using var legacyDesktop = await ConnectDesktopStreamAsync(route, external.PreviewId, includeInteractive: false);
        using var downgradeMsg = await ReceiveControlMatchingAsync(receiverWs, root => root.GetProperty("type").GetString() == "settings");
        Assert.Equal("sharp", downgradeMsg.RootElement.GetProperty("quality").GetString());
        Assert.Equal(BrowserPreviewStreamProtocol.MaxPayloadBytes, downgradeMsg.RootElement.GetProperty("max_frame_bytes").GetInt32());
        Assert.Equal(3, downgradeMsg.RootElement.GetProperty("revision").GetInt32());

        using var legacyInitState = JsonDocument.Parse(await ReceiveTextWsAsync(legacyDesktop));
        Assert.False(legacyInitState.RootElement.GetProperty("stream").TryGetProperty("control", out _));
        Assert.False(legacyInitState.RootElement.GetProperty("stream").TryGetProperty("max_frame_bytes", out _));
        Assert.False(legacyInitState.RootElement.GetProperty("stream").TryGetProperty("downgrade_reason", out _));
        Assert.False(legacyInitState.RootElement.GetProperty("preview").TryGetProperty("site_origin", out _));
        Assert.Equal("sharp", legacyInitState.RootElement.GetProperty("stream").GetProperty("requested").GetProperty("quality").GetString());
        Assert.False(legacyInitState.RootElement.GetProperty("stream").GetProperty("applied").TryGetProperty("encoding", out _));
        // Initial packet on legacyDesktop falls back to initial <=768 KiB PNG, never the 850 KiB frame.
        var legacyInitBinary = await ReceiveBinaryWsAsync(legacyDesktop);
        Assert.True(legacyInitBinary.Length <= BrowserPreviewStreamProtocol.MaxBinaryMessageBytes);

        using var interactiveDowngradedState = await ReceiveControlMatchingAsync(interactiveDesktop, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").TryGetProperty("downgrade_reason", out var dr) &&
            dr.GetString() == "legacy_viewer");
        Assert.Equal("original", interactiveDowngradedState.RootElement.GetProperty("stream").GetProperty("requested").GetProperty("quality").GetString());
        Assert.Equal(BrowserPreviewStreamProtocol.MaxPayloadBytes,
            interactiveDowngradedState.RootElement.GetProperty("stream").GetProperty("effective_max_frame_bytes").GetInt32());

        var smallJpeg = Convert.FromBase64String(SmallJpegBase64);
        var smallPacket = BrowserPreviewStreamProtocol.BuildPacket(
            new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingJpeg, 0, 80, 2, 300, 2, 3),
            smallJpeg);
        await receiverWs.SendAsync(smallPacket, WebSocketMessageType.Binary, true, CancellationToken.None);

        var (interactiveSmall, legacySmall) = (await ReceiveNextBinaryAsync(interactiveDesktop), await ReceiveNextBinaryAsync(legacyDesktop));
        Assert.True(BrowserPreviewStreamProtocol.TryParseFrame(interactiveSmall, BrowserPreviewStreamProtocol.MaxLargePayloadBytes, out var intSmallHdr, out _));
        Assert.Equal(2u, intSmallHdr.FrameSequence);
        Assert.True(BrowserPreviewStreamProtocol.TryParseFrame(legacySmall, out var legacyHdr, out _));
        Assert.Equal(2u, legacyHdr.FrameSequence);

        // Stats with encoding="image/jpeg" reaches interactive desktop and strips encoding for legacy desktop.
        await SendTextWsAsync(receiverWs, """{"type":"stats","actual_fps":12.5,"width":1920,"height":1080,"quality":"sharp","encoding":"image/jpeg","jpeg_quality":85,"dropped":3,"buffered_bytes":0}""");
        using var interactiveStats = await ReceiveControlMatchingAsync(interactiveDesktop, root => root.GetProperty("type").GetString() == "stats");
        Assert.Equal("image/jpeg", interactiveStats.RootElement.GetProperty("stats").GetProperty("encoding").GetString());
        Assert.Equal(3, interactiveStats.RootElement.GetProperty("stats").GetProperty("dropped").GetInt32());
        using var legacyStats = await ReceiveControlMatchingAsync(legacyDesktop, root => root.GetProperty("type").GetString() == "stats");
        Assert.Equal("sharp", legacyStats.RootElement.GetProperty("stats").GetProperty("quality").GetString());
        Assert.False(legacyStats.RootElement.GetProperty("stats").TryGetProperty("encoding", out _));

        // Legacy WS desktop leaves -> Hub automatically restores quality="original" + 8 MiB ceiling and clears downgrade_reason.
        await legacyDesktop.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        using var restoreMsg = await ReceiveControlMatchingAsync(receiverWs, root => root.GetProperty("type").GetString() == "settings");
        Assert.Equal("original", restoreMsg.RootElement.GetProperty("quality").GetString());
        Assert.Equal(BrowserPreviewStreamProtocol.MaxLargePayloadBytes, restoreMsg.RootElement.GetProperty("max_frame_bytes").GetInt32());
        Assert.Equal(4, restoreMsg.RootElement.GetProperty("revision").GetInt32());

        using var restoredInteractiveState = await ReceiveControlMatchingAsync(interactiveDesktop, root =>
            root.GetProperty("type").GetString() == "state" &&
            !root.GetProperty("stream").TryGetProperty("downgrade_reason", out _));
        Assert.Equal(BrowserPreviewStreamProtocol.MaxLargePayloadBytes,
            restoredInteractiveState.RootElement.GetProperty("stream").GetProperty("effective_max_frame_bytes").GetInt32());
    }

    [Fact]
    public async Task Control_handover_conflict_fencing_and_disconnect_auto_release()
    {
        using var route = await RouteAsync();
        var preview = OpenExternal(route, "https://login.example.com/auth");
        Assert.True((await ReportAsync(route, preview)).Accepted);

        // First test legacy receiver without control-v1 -> acquire rejected with unsupported_capability.
        using (var legacyReceiver = await ConnectReceiverStreamAsync(route))
        {
            await SendHelloAsync(legacyReceiver, route, preview.PreviewId,
                [BrowserPreviewStreamProtocol.CapabilityFrameStreamV1, BrowserPreviewStreamProtocol.CapabilitySettingsV1]);
            _ = await ReceiveTextWsAsync(legacyReceiver); // welcome
            using var desktop = await ConnectDesktopStreamAsync(route, preview.PreviewId, includeInteractive: true);
            _ = await ReceiveTextWsAsync(legacyReceiver); // viewers=1
            _ = await ReceiveTextWsAsync(desktop); // state
            _ = await ReceiveBinaryWsAsync(desktop);

            await SendTextWsAsync(desktop, """{"type":"control","action":"acquire"}""");
            using var rejected = await ReceiveControlMatchingAsync(desktop, root => root.GetProperty("type").GetString() == "control_rejected");
            Assert.Equal("unsupported_capability", rejected.RootElement.GetProperty("reason").GetString());
            await desktop.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
            await legacyReceiver.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }

        // Now attach interactive receiver with control-v1.
        using var receiverWs = await ConnectReceiverStreamAsync(route);
        await SendHelloAsync(receiverWs, route, preview.PreviewId,
            [BrowserPreviewStreamProtocol.CapabilityFrameStreamV1, BrowserPreviewStreamProtocol.CapabilitySettingsV1,
             BrowserPreviewStreamProtocol.CapabilityControlV1, BrowserPreviewStreamProtocol.CapabilityQualityOriginalV1]);
        using var welcome = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal("welcome", welcome.RootElement.GetProperty("type").GetString());
        Assert.Equal(0, welcome.RootElement.GetProperty("viewer_count").GetInt32());
        Assert.Equal("agent", welcome.RootElement.GetProperty("control").GetProperty("controller").GetString());

        using var desktop1 = await ConnectDesktopStreamAsync(route, preview.PreviewId, includeInteractive: true);
        using (var rxV1 = await ReceiveControlMatchingAsync(receiverWs, root =>
            root.GetProperty("type").GetString() == "viewers" &&
            root.GetProperty("count").GetInt32() == 1))
        {
            Assert.Equal(1, rxV1.RootElement.GetProperty("count").GetInt32());
        }
        using var init1 = await ReceiveControlMatchingAsync(desktop1, root => root.GetProperty("type").GetString() == "state");
        Assert.Equal("agent", init1.RootElement.GetProperty("stream").GetProperty("control").GetProperty("controller").GetString());
        Assert.False(init1.RootElement.GetProperty("stream").GetProperty("control").GetProperty("owned_by_self").GetBoolean());
        _ = await ReceiveNextBinaryAsync(desktop1);

        using var desktop2 = await ConnectDesktopStreamAsync(route, preview.PreviewId, includeInteractive: true);
        using (var rxV2 = await ReceiveControlMatchingAsync(receiverWs, root =>
            root.GetProperty("type").GetString() == "viewers" &&
            root.GetProperty("count").GetInt32() == 2))
        {
            Assert.Equal(2, rxV2.RootElement.GetProperty("count").GetInt32());
        }
        _ = await ReceiveControlMatchingAsync(desktop2, root => root.GetProperty("type").GetString() == "state");
        _ = await ReceiveNextBinaryAsync(desktop2);
        using (var d1V2 = await ReceiveControlMatchingAsync(desktop1, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("viewer_count").GetInt32() == 2))
        {
            Assert.Equal(2, d1V2.RootElement.GetProperty("stream").GetProperty("viewer_count").GetInt32());
        }

        // Desktop 1 acquires control -> revision 1.
        await SendTextWsAsync(desktop1, """{"type":"control","action":"acquire"}""");
        using var rxCtrl1 = await ReceiveControlMatchingAsync(receiverWs, root =>
            root.GetProperty("type").GetString() == "control" &&
            root.GetProperty("revision").GetInt32() == 1);
        Assert.Equal("user", rxCtrl1.RootElement.GetProperty("controller").GetString());
        Assert.Equal("user_takeover", rxCtrl1.RootElement.GetProperty("reason").GetString());

        using var d1Acquire = await ReceiveControlMatchingAsync(desktop1, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("revision").GetInt32() == 1);
        using var d2Acquire = await ReceiveControlMatchingAsync(desktop2, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("revision").GetInt32() == 1);
        Assert.True(d1Acquire.RootElement.GetProperty("stream").GetProperty("control").GetProperty("owned_by_self").GetBoolean());
        Assert.False(d2Acquire.RootElement.GetProperty("stream").GetProperty("control").GetProperty("owned_by_self").GetBoolean());
        Assert.Equal("agent", d1Acquire.RootElement.GetProperty("stream").GetProperty("control").GetProperty("applied_controller").GetString());

        // Desktop 2 trying to acquire while desktop 1 owns control is rejected.
        await SendTextWsAsync(desktop2, """{"type":"control","action":"acquire"}""");
        using var d2Conflict = await ReceiveControlMatchingAsync(desktop2, root => root.GetProperty("type").GetString() == "control_rejected");
        Assert.Equal("already_controlled", d2Conflict.RootElement.GetProperty("reason").GetString());

        // Receiver confirms takeover via control_state.
        await SendTextWsAsync(receiverWs, """{"type":"control_state","controller":"user","revision":1,"applied":true,"reason":"paused_agent"}""");
        using var d1Applied = await ReceiveControlMatchingAsync(desktop1, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("applied_revision").GetInt32() == 1);
        using var d2Applied = await ReceiveControlMatchingAsync(desktop2, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("applied_revision").GetInt32() == 1);
        Assert.Equal("user", d1Applied.RootElement.GetProperty("stream").GetProperty("control").GetProperty("applied_controller").GetString());
        Assert.Equal(1, d1Applied.RootElement.GetProperty("stream").GetProperty("control").GetProperty("applied_revision").GetInt32());
        Assert.Equal("user", d2Applied.RootElement.GetProperty("stream").GetProperty("control").GetProperty("applied_controller").GetString());

        // Desktop 1 explicitly hands back control -> revision 2.
        await SendTextWsAsync(desktop1, """{"type":"control","action":"release"}""");
        using var rxCtrl2 = await ReceiveControlMatchingAsync(receiverWs, root =>
            root.GetProperty("type").GetString() == "control" &&
            root.GetProperty("revision").GetInt32() == 2);
        Assert.Equal("agent", rxCtrl2.RootElement.GetProperty("controller").GetString());
        Assert.Equal(2, rxCtrl2.RootElement.GetProperty("revision").GetInt32());
        using (var d1Rel = await ReceiveControlMatchingAsync(desktop1, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("revision").GetInt32() == 2))
        {
            Assert.False(d1Rel.RootElement.GetProperty("stream").GetProperty("control").GetProperty("owned_by_self").GetBoolean());
        }
        _ = await ReceiveControlMatchingAsync(desktop2, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("revision").GetInt32() == 2);
        await SendTextWsAsync(receiverWs, """{"type":"control_state","controller":"agent","revision":2,"applied":true,"reason":"resumed_agent"}""");
        using (var d1RelApp = await ReceiveControlMatchingAsync(desktop1, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("applied_revision").GetInt32() == 2))
        {
            Assert.Equal("agent", d1RelApp.RootElement.GetProperty("stream").GetProperty("control").GetProperty("applied_controller").GetString());
        }
        _ = await ReceiveControlMatchingAsync(desktop2, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("applied_revision").GetInt32() == 2);

        // Desktop 2 acquires control (revision 3) then disconnects -> Hub auto-releases to agent (revision 4).
        await SendTextWsAsync(desktop2, """{"type":"control","action":"acquire"}""");
        using var rxCtrl3 = await ReceiveControlMatchingAsync(receiverWs, root =>
            root.GetProperty("type").GetString() == "control" &&
            root.GetProperty("revision").GetInt32() == 3);
        Assert.Equal("user", rxCtrl3.RootElement.GetProperty("controller").GetString());
        Assert.Equal(3, rxCtrl3.RootElement.GetProperty("revision").GetInt32());
        _ = await ReceiveControlMatchingAsync(desktop1, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("revision").GetInt32() == 3);
        using (var d2Acq = await ReceiveControlMatchingAsync(desktop2, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("revision").GetInt32() == 3))
        {
            Assert.True(d2Acq.RootElement.GetProperty("stream").GetProperty("control").GetProperty("owned_by_self").GetBoolean());
        }

        await desktop2.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        using var rxAutoRelease = await ReceiveControlMatchingAsync(receiverWs, root =>
            root.GetProperty("type").GetString() == "control" &&
            root.GetProperty("revision").GetInt32() == 4);
        Assert.Equal("agent", rxAutoRelease.RootElement.GetProperty("controller").GetString());
        Assert.Equal(4, rxAutoRelease.RootElement.GetProperty("revision").GetInt32());
        Assert.Equal("subscriber_disconnected", rxAutoRelease.RootElement.GetProperty("reason").GetString());
        using (var rxViewersDown = await ReceiveControlMatchingAsync(receiverWs, root =>
            root.GetProperty("type").GetString() == "viewers" &&
            root.GetProperty("count").GetInt32() == 1))
        {
            Assert.Equal(1, rxViewersDown.RootElement.GetProperty("count").GetInt32());
        }
        // Verify desktop1 receives the updated control & viewer count state.
        using var d1AfterDisconnect = await ReceiveControlMatchingAsync(desktop1, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("controller").GetString() == "agent" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("revision").GetInt32() == 4);
        Assert.Equal("subscriber_disconnected", d1AfterDisconnect.RootElement.GetProperty("stream").GetProperty("control").GetProperty("reason").GetString());
        Assert.Equal(1, d1AfterDisconnect.RootElement.GetProperty("stream").GetProperty("viewer_count").GetInt32());

        // Publisher disconnect also releases user control cleanly.
        await SendTextWsAsync(desktop1, """{"type":"control","action":"acquire"}""");
        using var rxCtrl5 = await ReceiveControlMatchingAsync(receiverWs, root =>
            root.GetProperty("type").GetString() == "control" &&
            root.GetProperty("revision").GetInt32() == 5);
        Assert.Equal("user", rxCtrl5.RootElement.GetProperty("controller").GetString());
        using var d1Rev5 = await ReceiveControlMatchingAsync(desktop1, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("revision").GetInt32() == 5);
        Assert.True(d1Rev5.RootElement.GetProperty("stream").GetProperty("control").GetProperty("owned_by_self").GetBoolean());
        await receiverWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "gone", CancellationToken.None);
        using var d1PubGone = await ReceiveControlMatchingAsync(desktop1, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("controller").GetString() == "agent" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("reason").GetString() == "publisher_disconnected");
        Assert.Equal("agent", d1PubGone.RootElement.GetProperty("stream").GetProperty("control").GetProperty("applied_controller").GetString());
        Assert.Equal(6, d1PubGone.RootElement.GetProperty("stream").GetProperty("control").GetProperty("revision").GetInt32());
        Assert.False(d1PubGone.RootElement.GetProperty("stream").GetProperty("connected").GetBoolean());
        await desktop1.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Fact]
    public async Task Clean_close_settles_control_release_and_detach_before_close_handshake_returns()
    {
        using var route = await RouteAsync();
        var preview = OpenExternal(route, "https://login.example.com/settle");
        Assert.True((await ReportAsync(route, preview)).Accepted);

        using var receiverWs = await ConnectReceiverStreamAsync(route);
        await SendHelloAsync(receiverWs, route, preview.PreviewId,
            [BrowserPreviewStreamProtocol.CapabilityFrameStreamV1, BrowserPreviewStreamProtocol.CapabilitySettingsV1,
             BrowserPreviewStreamProtocol.CapabilityControlV1, BrowserPreviewStreamProtocol.CapabilityQualityOriginalV1]);
        _ = await ReceiveControlMatchingAsync(receiverWs, root => root.GetProperty("type").GetString() == "welcome");

        using var desktop1 = await ConnectDesktopStreamAsync(route, preview.PreviewId, includeInteractive: true);
        _ = await ReceiveControlMatchingAsync(receiverWs, root => root.GetProperty("type").GetString() == "viewers" && root.GetProperty("count").GetInt32() == 1);
        _ = await ReceiveControlMatchingAsync(desktop1, root => root.GetProperty("type").GetString() == "state");

        await SendTextWsAsync(desktop1, """{"type":"control","action":"acquire"}""");
        _ = await ReceiveControlMatchingAsync(receiverWs, root => root.GetProperty("type").GetString() == "control" && root.GetProperty("revision").GetInt32() == 1);
        _ = await ReceiveControlMatchingAsync(desktop1, root => root.GetProperty("type").GetString() == "state" && root.GetProperty("stream").GetProperty("control").GetProperty("revision").GetInt32() == 1);

        // Immediately after desktop1 CloseAsync completes, a new subscriber can acquire control (no already_controlled race).
        await desktop1.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);

        using var desktop2 = await ConnectDesktopStreamAsync(route, preview.PreviewId, includeInteractive: true);
        using var d2Init = await ReceiveControlMatchingAsync(desktop2, root => root.GetProperty("type").GetString() == "state");
        Assert.Equal("agent", d2Init.RootElement.GetProperty("stream").GetProperty("control").GetProperty("controller").GetString());
        Assert.Equal(2, d2Init.RootElement.GetProperty("stream").GetProperty("control").GetProperty("revision").GetInt32());
        Assert.Equal("subscriber_disconnected", d2Init.RootElement.GetProperty("stream").GetProperty("control").GetProperty("reason").GetString());

        await SendTextWsAsync(desktop2, """{"type":"control","action":"acquire"}""");
        using var rxCtrl3 = await ReceiveControlMatchingAsync(receiverWs, root => root.GetProperty("type").GetString() == "control" && root.GetProperty("revision").GetInt32() == 3);
        Assert.Equal("user", rxCtrl3.RootElement.GetProperty("controller").GetString());
        _ = await ReceiveControlMatchingAsync(desktop2, root => root.GetProperty("type").GetString() == "state" && root.GetProperty("stream").GetProperty("control").GetProperty("revision").GetInt32() == 3);

        // Immediately after receiver CloseAsync completes, publisher is detached and control is returned to agent.
        await receiverWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        var currentPreview = Assert.Single(await Admin.ListBrowserPreviewsAsync(route.ProjectId, route.BranchId));
        Assert.False(currentPreview.StreamConnected);

        await desktop2.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Fact]
    public async Task Input_forwarding_receipts_chinese_ime_fencing_throttling_and_privacy()
    {
        const string sensitiveImeText = "你好世界_SensitiveInput42";
        using var route = await RouteAsync();
        var originalCursor = (await Queries.GetSnapshotAsync(route.ProjectId)).EventCursor;
        var preview = OpenExternal(route, "https://portal.example.com/login");
        Assert.True((await ReportAsync(route, preview)).Accepted);

        using var receiverWs = await ConnectReceiverStreamAsync(route);
        await SendHelloAsync(receiverWs, route, preview.PreviewId,
            [BrowserPreviewStreamProtocol.CapabilityFrameStreamV1, BrowserPreviewStreamProtocol.CapabilitySettingsV1,
             BrowserPreviewStreamProtocol.CapabilityControlV1, BrowserPreviewStreamProtocol.CapabilityQualityOriginalV1,
             BrowserPreviewStreamProtocol.CapabilityNavigationNoticeV1]);
        using var noticeWelcome = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Contains(noticeWelcome.RootElement.GetProperty("capabilities").EnumerateArray(), c => c.GetString() == BrowserPreviewStreamProtocol.CapabilityNavigationNoticeV1);

        // Use RemoteServiceFactory + RemoteBrowserPreviewStream as Desktop 1!
        var testServer = fixture.App.GetTestServer();
        using var desktopHttp = testServer.CreateClient();
        await using var remote = new RemoteServiceFactory(new DesktopConnectionOptions
        {
            ServerUrl = "http://localhost",
            AccessToken = ServerTestFixture.DesktopToken
        }, desktopHttp)
        {
            WebSocketConnector = async (wsUri, headers, subprotocol, ct) =>
            {
                var client = testServer.CreateWebSocketClient();
                client.SubProtocols.Add(subprotocol);
                client.ConfigureRequest = req =>
                {
                    foreach (var pair in headers)
                        req.Headers[pair.Key] = pair.Value;
                };
                return await client.ConnectAsync(wsUri, ct);
            }
        };
        Assert.True((await remote.ProbeAsync()).Meta.Entries.ReceiverBrowserInteractive);

        await using var desktop1 = await remote.ConnectBrowserPreviewStreamAsync(route.ProjectId, route.BranchId, preview.PreviewId);
        using var d1Cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var d1Messages = new List<BrowserPreviewStreamMessage>();
        var d1Reader = Task.Run(async () =>
        {
            await foreach (var msg in desktop1.ReadAsync(d1Cts.Token))
                lock (d1Messages) d1Messages.Add(msg);
        });

        _ = await ReceiveTextWsAsync(receiverWs); // viewers=1
        using var observer2 = await ConnectDesktopStreamAsync(route, preview.PreviewId, includeInteractive: true);
        _ = await ReceiveTextWsAsync(receiverWs); // viewers=2
        _ = await ReceiveTextWsAsync(observer2);
        _ = await ReceiveBinaryWsAsync(observer2);

        // Input before acquiring control is fenced by Hub.
        await desktop1.SendInputAsync(new BrowserPreviewInputCommand
        {
            ControlRevision = 0, InputSeq = 1, Event = BrowserPreviewInputEvents.MouseDown,
            X = 10, Y = 20, Button = BrowserPreviewMouseButtons.Left
        });
        var rejectedBefore = await WaitForAsync(d1Messages, m => m.Type == "input_ack" && m.InputAck?.InputSeq == 1);
        Assert.False(rejectedBefore.InputAck!.Accepted);
        Assert.Equal("not_in_control", rejectedBefore.InputAck.Reason);

        // Desktop 1 acquires control -> revision 1.
        await desktop1.SendControlAsync(BrowserPreviewControlActions.Acquire);
        using var rxAcquire = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal("user", rxAcquire.RootElement.GetProperty("controller").GetString());
        Assert.Equal(1, rxAcquire.RootElement.GetProperty("revision").GetInt32());
        _ = await WaitForAsync(d1Messages, m => m.Type == "state" && m.Stream?.Control is { OwnedBySelf: true, Revision: 1 });
        _ = await ReceiveTextWsAsync(observer2);

        // Inputs arriving BEFORE Receiver confirms control_state(user, 1) are rejected with control_pending.
        await desktop1.SendInputAsync(new BrowserPreviewInputCommand
        {
            ControlRevision = 1, InputSeq = 1, Event = BrowserPreviewInputEvents.MouseDown,
            X = 10, Y = 20, Button = BrowserPreviewMouseButtons.Left
        });
        var pendingAck = await WaitForAsync(d1Messages, m => m.Type == "input_ack" && m.InputAck?.Reason == "control_pending");
        Assert.False(pendingAck.InputAck!.Accepted);
        Assert.Equal(1, pendingAck.InputAck.InputSeq);

        // Receiver confirms takeover -> applied_controller == "user", applied_revision == 1.
        await SendTextWsAsync(receiverWs, """{"type":"control_state","controller":"user","revision":1,"applied":true,"reason":"paused_agent"}""");
        _ = await WaitForAsync(d1Messages, m => m.Type == "state" && m.Stream?.Control is { AppliedController: "user", AppliedRevision: 1 });
        _ = await ReceiveTextWsAsync(observer2);

        foreach (var reason in new[] { "popup_blocked", "navigation_blocked" })
        {
            await SendTextWsAsync(receiverWs, $$"""{"type":"navigation_notice","reason":"{{reason}}"}""");
            _ = await WaitForAsync(d1Messages, m => m.Type == "navigation_notice" && m.NavigationNotice == reason);
        }

        // Non-controlling observer2 input is rejected immediately.
        await SendTextWsAsync(observer2, """{"type":"input","control_revision":1,"input_seq":99,"event":"release_all"}""");
        using var obs2Reject = JsonDocument.Parse(await ReceiveTextWsAsync(observer2));
        Assert.Equal("input_ack", obs2Reject.RootElement.GetProperty("type").GetString());
        Assert.False(obs2Reject.RootElement.GetProperty("accepted").GetBoolean());
        Assert.Equal("not_in_control", obs2Reject.RootElement.GetProperty("reason").GetString());

        // Stale control_revision is fenced.
        await desktop1.SendInputAsync(new BrowserPreviewInputCommand
        {
            ControlRevision = 0, InputSeq = 1, Event = BrowserPreviewInputEvents.ReleaseAll
        });
        var staleAck = await WaitForAsync(d1Messages, m => m.Type == "input_ack" && m.InputAck?.Reason == "stale_revision");
        Assert.False(staleAck.InputAck!.Accepted);

        // Option A sequential inputs starting at input_seq=1..8 flow to Receiver one at a time.
        var sequence = new[]
        {
            new BrowserPreviewInputCommand { ControlRevision = 1, InputSeq = 1, Event = BrowserPreviewInputEvents.MouseDown, X = 120, Y = 220, ViewportWidth = 1280, ViewportHeight = 720, Button = BrowserPreviewMouseButtons.Left, ClickCount = 1 },
            new BrowserPreviewInputCommand { ControlRevision = 1, InputSeq = 2, Event = BrowserPreviewInputEvents.MouseMove, X = 320, Y = 220, ViewportWidth = 1280, ViewportHeight = 720 },
            new BrowserPreviewInputCommand { ControlRevision = 1, InputSeq = 3, Event = BrowserPreviewInputEvents.MouseUp, X = 320, Y = 220, ViewportWidth = 1280, ViewportHeight = 720, Button = BrowserPreviewMouseButtons.Left, ClickCount = 1 },
            new BrowserPreviewInputCommand { ControlRevision = 1, InputSeq = 4, Event = BrowserPreviewInputEvents.Wheel, X = 320, Y = 220, DeltaX = 0, DeltaY = -240 },
            new BrowserPreviewInputCommand { ControlRevision = 1, InputSeq = 5, Event = BrowserPreviewInputEvents.KeyDown, Key = "A", Code = "KeyA", Modifiers = ["Shift"] },
            new BrowserPreviewInputCommand { ControlRevision = 1, InputSeq = 6, Event = BrowserPreviewInputEvents.KeyUp, Key = "A", Code = "KeyA", Modifiers = ["Shift"] },
            new BrowserPreviewInputCommand { ControlRevision = 1, InputSeq = 7, Event = BrowserPreviewInputEvents.TextInput, Text = sensitiveImeText },
            new BrowserPreviewInputCommand { ControlRevision = 1, InputSeq = 8, Event = BrowserPreviewInputEvents.ReleaseAll }
        };
        foreach (var cmd in sequence)
        {
            await desktop1.SendInputAsync(cmd);
            using var rxInput = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
            Assert.Equal("input", rxInput.RootElement.GetProperty("type").GetString());
            Assert.Equal(cmd.Event, rxInput.RootElement.GetProperty("event").GetString());
            Assert.Equal(cmd.InputSeq, rxInput.RootElement.GetProperty("input_seq").GetInt64());
            if (cmd.Event == BrowserPreviewInputEvents.TextInput)
                Assert.Equal(sensitiveImeText, rxInput.RootElement.GetProperty("text").GetString());

            await SendTextWsAsync(receiverWs,
                $$"""{"type":"input_ack","control_revision":1,"input_seq":{{cmd.InputSeq}},"accepted":true}""");
            var ack = await WaitForAsync(d1Messages, m => m.Type == "input_ack" && m.InputAck?.ControlRevision == 1 && m.InputAck.InputSeq == cmd.InputSeq && m.InputAck.Accepted);
            Assert.True(ack.InputAck!.Accepted);
        }

        // Resending exact last completed input_seq=8 replays cached input_ack without re-executing on Receiver.
        lock (d1Messages) d1Messages.RemoveAll(m => m.Type == "input_ack");
        await desktop1.SendInputAsync(new BrowserPreviewInputCommand
        {
            ControlRevision = 1, InputSeq = 8, Event = BrowserPreviewInputEvents.ReleaseAll
        });
        var replayedAck = await WaitForAsync(d1Messages, m => m.Type == "input_ack" && m.InputAck?.InputSeq == 8);
        Assert.True(replayedAck.InputAck!.Accepted);

        // Concurrent second input before ack -> input_pending AND auto-release control to agent (rev 2).
        await desktop1.SendInputAsync(new BrowserPreviewInputCommand
        {
            ControlRevision = 1, InputSeq = 9, Event = BrowserPreviewInputEvents.MouseMove, X = 150, Y = 100
        });
        using var inFlightMsg = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal(9, inFlightMsg.RootElement.GetProperty("input_seq").GetInt64());
        await desktop1.SendInputAsync(new BrowserPreviewInputCommand
        {
            ControlRevision = 1, InputSeq = 10, Event = BrowserPreviewInputEvents.MouseUp, X = 150, Y = 100, Button = BrowserPreviewMouseButtons.Left
        });
        var pendingConflict = await WaitForAsync(d1Messages, m => m.Type == "input_ack" && m.InputAck?.Reason == "input_pending");
        Assert.False(pendingConflict.InputAck!.Accepted);
        Assert.Equal(10, pendingConflict.InputAck.InputSeq);
        using var autoReleasePending = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal("control", autoReleasePending.RootElement.GetProperty("type").GetString());
        Assert.Equal("agent", autoReleasePending.RootElement.GetProperty("controller").GetString());
        Assert.Equal(2, autoReleasePending.RootElement.GetProperty("revision").GetInt32());
        Assert.Equal("input_pending", autoReleasePending.RootElement.GetProperty("reason").GetString());
        await SendTextWsAsync(receiverWs, """{"type":"control_state","controller":"agent","revision":2,"applied":true}""");
        _ = await ReceiveTextWsAsync(observer2); // state rev 2 requested
        _ = await ReceiveTextWsAsync(observer2); // state rev 2 applied

        // Re-acquire control (rev 3) -> failed settled ack (accepted=false) preserves original accepted=false on resend,
        // and skipped input_seq triggers sequence_gap + auto-release (rev 4).
        await desktop1.SendControlAsync(BrowserPreviewControlActions.Acquire);
        using var rxRev3 = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal(3, rxRev3.RootElement.GetProperty("revision").GetInt32());
        await SendTextWsAsync(receiverWs, """{"type":"control_state","controller":"user","revision":3,"applied":true}""");
        _ = await WaitForAsync(d1Messages, m => m.Type == "state" && m.Stream?.Control is { OwnedBySelf: true, Revision: 3, AppliedRevision: 3 });

        await desktop1.SendInputAsync(new BrowserPreviewInputCommand
        {
            ControlRevision = 3, InputSeq = 1, Event = BrowserPreviewInputEvents.MouseDown, X = 10, Y = 10, Button = BrowserPreviewMouseButtons.Left
        });
        _ = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        await SendTextWsAsync(receiverWs, """{"type":"input_ack","control_revision":3,"input_seq":1,"accepted":false,"reason":"action_failed"}""");
        var failedFirst = await WaitForAsync(d1Messages, m => m.Type == "input_ack" && m.InputAck is { ControlRevision: 3, InputSeq: 1 });
        Assert.False(failedFirst.InputAck!.Accepted);
        Assert.Equal("action_failed", failedFirst.InputAck.Reason);

        lock (d1Messages) d1Messages.RemoveAll(m => m.Type == "input_ack");
        await desktop1.SendInputAsync(new BrowserPreviewInputCommand
        {
            ControlRevision = 3, InputSeq = 1, Event = BrowserPreviewInputEvents.MouseDown, X = 10, Y = 10, Button = BrowserPreviewMouseButtons.Left
        });
        var replayedFailed = await WaitForAsync(d1Messages, m => m.Type == "input_ack" && m.InputAck is { ControlRevision: 3, InputSeq: 1 });
        Assert.False(replayedFailed.InputAck!.Accepted);
        Assert.Equal("action_failed", replayedFailed.InputAck.Reason);

        // Skipped seq=5 when expected is 2 -> sequence_gap + auto-release to agent (rev 4).
        await desktop1.SendInputAsync(new BrowserPreviewInputCommand
        {
            ControlRevision = 3, InputSeq = 5, Event = BrowserPreviewInputEvents.ReleaseAll
        });
        var gapAck = await WaitForAsync(d1Messages, m => m.Type == "input_ack" && m.InputAck?.Reason == "sequence_gap");
        Assert.False(gapAck.InputAck!.Accepted);
        Assert.Equal(5, gapAck.InputAck.InputSeq);
        using var autoReleaseGap = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs));
        Assert.Equal("control", autoReleaseGap.RootElement.GetProperty("type").GetString());
        Assert.Equal("agent", autoReleaseGap.RootElement.GetProperty("controller").GetString());
        Assert.Equal(4, autoReleaseGap.RootElement.GetProperty("revision").GetInt32());
        Assert.Equal("sequence_gap", autoReleaseGap.RootElement.GetProperty("reason").GetString());

        d1Cts.Cancel();
        try { await d1Reader; } catch (OperationCanceledException) { }

        // Deterministic Wait-mode channel-full overflow test: BoundedChannelFullMode.Wait refuses overflow cleanly with throttled ack + auto-release.
        var previews = fixture.GetService<BrowserPreviewService>();
        var bpPreview = OpenExternal(route, "https://app.example.com/backpressure");
        Assert.True((await ReportAsync(route, bpPreview)).Accepted);
        var connectorPrincipal = new ExecutionPrincipal(
            "fixed-preview-connector",
            PrincipalKind.Connector,
            route.World.Team.TeamId,
            route.World.Developer.Agent.AgentId,
            route.World.Developer.Connector.ConnectorId,
            route.World.Developer.AccessTokenId,
            new HashSet<Guid> { route.ProjectId },
            new HashSet<string>());
        using var bpPublisher = await previews.AttachPublisherAsync(route.ProjectId, connectorPrincipal, new BrowserPreviewStreamHello
        {
            Type = "hello",
            Protocol = BrowserPreviewStreamProtocol.ProtocolVersion,
            PreviewId = bpPreview.PreviewId,
            MembershipId = route.MembershipId,
            ReceiverInstanceId = route.InstanceId,
            Generation = route.Binding.Generation,
            WorkspaceRequestId = route.Binding.RequestId,
            BranchId = route.BranchId,
            MaxFrameBytes = BrowserPreviewStreamProtocol.MaxLargePayloadBytes,
            Capabilities =
            [
                BrowserPreviewStreamProtocol.CapabilityFrameStreamV1,
                BrowserPreviewStreamProtocol.CapabilitySettingsV1,
                BrowserPreviewStreamProtocol.CapabilityControlV1,
                BrowserPreviewStreamProtocol.CapabilityQualityOriginalV1
            ]
        });
        try
        {
            using var bpSub = await previews.SubscribeDesktopAsync(route.ProjectId, route.BranchId, bpPreview.PreviewId, supportsInteractive: true);
            try
            {
                previews.RequestControl(bpSub, BrowserPreviewControlActions.Acquire);
                previews.AcceptPublisherControlState(bpPublisher, BrowserPreviewControllers.User, 1, applied: true, "ok");
                while (bpSub.ControlReader.TryRead(out _)) { }
                while (bpPublisher.OutboundControlReader.TryRead(out _)) { }

                // Saturate default capacity=64 Wait channel without draining OutboundInputReader so input 65 triggers throttled + auto-release.
                for (long seq = 1; seq <= 64; seq++)
                {
                    previews.ForwardDesktopInput(bpSub, new BrowserPreviewInputCommand
                    {
                        ControlRevision = 1,
                        InputSeq = seq,
                        Event = BrowserPreviewInputEvents.MouseDown,
                        X = 120,
                        Y = 120,
                        Button = BrowserPreviewMouseButtons.Left
                    });
                    Assert.True(previews.AcceptPublisherInputAck(bpPublisher, new BrowserPreviewInputAck
                    {
                        ControlRevision = 1,
                        InputSeq = seq,
                        Accepted = true
                    }));
                    while (bpSub.InputAckReader.TryRead(out _)) { }
                }
                previews.ForwardDesktopInput(bpSub, new BrowserPreviewInputCommand
                {
                    ControlRevision = 1,
                    InputSeq = 65,
                    Event = BrowserPreviewInputEvents.MouseDown,
                    X = 120,
                    Y = 120,
                    Button = BrowserPreviewMouseButtons.Left
                });

                Assert.True(bpSub.InputAckReader.TryRead(out var ackJson));
                using (var ackDoc = JsonDocument.Parse(ackJson!))
                {
                    Assert.Equal("input_ack", ackDoc.RootElement.GetProperty("type").GetString());
                    Assert.False(ackDoc.RootElement.GetProperty("accepted").GetBoolean());
                    Assert.Equal("throttled", ackDoc.RootElement.GetProperty("reason").GetString());
                }

                Assert.True(bpPublisher.OutboundControlReader.TryRead(out var releaseJson));
                using (var releaseDoc = JsonDocument.Parse(releaseJson!))
                {
                    Assert.Equal("control", releaseDoc.RootElement.GetProperty("type").GetString());
                    Assert.Equal("agent", releaseDoc.RootElement.GetProperty("controller").GetString());
                    Assert.Equal("throttled", releaseDoc.RootElement.GetProperty("reason").GetString());
                }
            }
            finally
            {
                previews.UnsubscribeDesktop(bpSub);
            }
        }
        finally
        {
            previews.DetachPublisher(bpPublisher);
        }

        // Privacy & isolation assertions: input text never touches SQLite events or server logs.
        Assert.Equal(originalCursor, (await Queries.GetSnapshotAsync(route.ProjectId)).EventCursor);
        Assert.DoesNotContain(fixture.Logs.Lines, line => line.Contains(sensitiveImeText, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Layout_viewport_v1_capability_negotiation_and_legacy_stripping()
    {
        using var route = await RouteAsync();

        // 1) Receiver WITH layout-viewport-v1 receives echo in welcome and forwards viewport ONLY to interactive clients.
        var openModern = OpenExternal(route, "https://app.example.com/view");
        Assert.True((await ReportAsync(route, openModern)).Accepted);

        using var receiverModern = await ConnectReceiverStreamAsync(route);
        await SendHelloAsync(receiverModern, route, openModern.PreviewId,
            [BrowserPreviewStreamProtocol.CapabilityFrameStreamV1, BrowserPreviewStreamProtocol.CapabilitySettingsV1,
             BrowserPreviewStreamProtocol.CapabilityControlV1, BrowserPreviewStreamProtocol.CapabilityQualityOriginalV1,
             BrowserPreviewStreamProtocol.CapabilityLayoutViewportV1]);
        using var welcomeModern = JsonDocument.Parse(await ReceiveTextWsAsync(receiverModern));
        Assert.Contains("layout-viewport-v1", welcomeModern.RootElement.GetProperty("capabilities")
            .EnumerateArray().Select(e => e.GetString()));

        using var desktopModern = await ConnectDesktopStreamAsync(route, openModern.PreviewId, includeInteractive: true);
        using var desktopLegacy = await ConnectDesktopStreamAsync(route, openModern.PreviewId, includeInteractive: false);
        _ = await ReceiveControlMatchingAsync(receiverModern, root => root.GetProperty("type").GetString() == "viewers");
        _ = await ReceiveControlMatchingAsync(desktopModern, root => root.GetProperty("type").GetString() == "state");
        _ = await ReceiveControlMatchingAsync(desktopLegacy, root => root.GetProperty("type").GetString() == "state");

        await SendTextWsAsync(receiverModern,
            """{"type":"applied","revision":1,"actual":{"fps":15,"width":1920,"height":1080,"quality":"sharp","encoding":"image/jpeg","viewport":{"width":1280,"height":720}}}""");
        using var appliedModern = await ReceiveControlMatchingAsync(desktopModern, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("applied").TryGetProperty("viewport", out _));
        Assert.Equal(1280, appliedModern.RootElement.GetProperty("stream").GetProperty("applied").GetProperty("viewport").GetProperty("width").GetInt32());
        Assert.Equal(720, appliedModern.RootElement.GetProperty("stream").GetProperty("applied").GetProperty("viewport").GetProperty("height").GetInt32());

        using var appliedLegacy = await ReceiveControlMatchingAsync(desktopLegacy, root =>
            root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("applied").GetProperty("width").GetInt32() == 1920);
        Assert.False(appliedLegacy.RootElement.GetProperty("stream").GetProperty("applied").TryGetProperty("viewport", out _));

        await SendTextWsAsync(receiverModern,
            """{"type":"stats","actual_fps":14.5,"width":1920,"height":1080,"quality":"sharp","encoding":"image/jpeg","viewport":{"width":1280,"height":720},"jpeg_quality":82,"dropped":0,"buffered_bytes":0}""");
        using var statsModern = await ReceiveControlMatchingAsync(desktopModern, root => root.GetProperty("type").GetString() == "stats");
        Assert.Equal(1280, statsModern.RootElement.GetProperty("stats").GetProperty("viewport").GetProperty("width").GetInt32());
        Assert.False(statsModern.RootElement.GetProperty("stats").TryGetProperty("frame_width", out _));
        Assert.False(statsModern.RootElement.GetProperty("stats").TryGetProperty("max_frame_bytes", out _));

        using var statsLegacy = await ReceiveControlMatchingAsync(desktopLegacy, root => root.GetProperty("type").GetString() == "stats");
        Assert.False(statsLegacy.RootElement.GetProperty("stats").TryGetProperty("viewport", out _));

        // Legacy HTTP RPC also strips applied.viewport and stats.viewport.
        var settingsMethod = typeof(IAdminService).GetMethod(nameof(IAdminService.UpdateBrowserPreviewStreamSettingsAsync))!;
        using var legacyRpc = DesktopRequest(HttpMethod.Post, DesktopProtocol.Path + "/rpc/admin", includeInteractive: false);
        legacyRpc.Content = JsonContent.Create(new DesktopCall
        {
            Method = DesktopProtocol.MethodKey(settingsMethod),
            Arguments =
            [
                JsonSerializer.SerializeToElement(route.ProjectId),
                JsonSerializer.SerializeToElement(route.BranchId),
                JsonSerializer.SerializeToElement(openModern.PreviewId),
                JsonSerializer.SerializeToElement(new BrowserPreviewStreamSettingsRequest { Fps = 15, Height = 720, Quality = BrowserPreviewStreamQuality.Sharp }, HarnessJson.Options)
            ]
        }, options: HarnessJson.Options);
        using var legacyRpcResp = await fixture.Client.SendAsync(legacyRpc);
        Assert.True(legacyRpcResp.IsSuccessStatusCode);
        using var legacyRpcDoc = JsonDocument.Parse(await legacyRpcResp.Content.ReadAsStringAsync());
        Assert.False(legacyRpcDoc.RootElement.GetProperty("applied").TryGetProperty("viewport", out _));
        Assert.False(legacyRpcDoc.RootElement.GetProperty("stats").TryGetProperty("viewport", out _));

        // 2) Receiver WITHOUT layout-viewport-v1 omits capability in welcome.
        var openOld = OpenExternal(route, "https://app.example.com/old");
        Assert.True((await ReportAsync(route, openOld)).Accepted);
        using var receiverOld = await ConnectReceiverStreamAsync(route);
        await SendHelloAsync(receiverOld, route, openOld.PreviewId,
            [BrowserPreviewStreamProtocol.CapabilityFrameStreamV1, BrowserPreviewStreamProtocol.CapabilitySettingsV1]);
        using var welcomeOld = JsonDocument.Parse(await ReceiveTextWsAsync(receiverOld));
        Assert.DoesNotContain("layout-viewport-v1", welcomeOld.RootElement.GetProperty("capabilities")
            .EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Mixed_http_legacy_snapshot_downgrades_original_png_never_leaks_oversized_and_recovers_on_lease_expiry()
    {
        await using var iso = new ServerTestFixture();
        await iso.InitializeAsync();
        var isoAdmin = iso.GetService<IAdminService>();
        var world = await iso.CreateWorldAsync(includeReviewer: false);
        var invited = (await isoAdmin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, iso.Options())).Data;
        var membershipId = invited.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var binding = (await isoAdmin.RequestReceiverSessionAsync(world.Project.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = membershipId }, iso.Options())).Data;
        using var route = new Route { World = world, MembershipId = membershipId, Binding = binding };

        var reportCmd = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId,
            InstanceStartedAt = route.StartedAt, Seq = ++route.Seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-preview-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" },
                [ReceiverCapabilityKeys.ConversationBranches] = new() { State = "supported" },
                [ReceiverCapabilityKeys.BranchSessions] = new() { State = "supported" },
                [ReceiverCapabilityKeys.TurnControls] = new() { State = "supported" }
            },
            Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle, ActivitySince = route.StartedAt,
            Queue = Queue(), WaitingInteractionIds = [], Workspace = Ready(route.Binding.Generation, route.Binding.RequestId, route.BranchId)
        };
        using (var rr = await iso.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(reportCmd, HarnessJson.Options), ReceiverKeys.Report(route.InstanceId, route.Seq)))
            Assert.True(rr.IsSuccessStatusCode);

        // Start with 1080p PNG (> 768 KiB) streaming from Receiver while only an interactive viewer watches.
        var preview = OpenExternal(route, "https://app.example.com/hd") with
        {
            FrameType = "image/jpeg", FrameBase64 = SmallJpegBase64, Width = 2, Height = 3
        };
        using (var postResp = await route.World.Developer.Client.PostAsJsonAsync(Endpoint(route.ProjectId), preview, HarnessJson.Options))
            Assert.True(postResp.IsSuccessStatusCode);

        var wsClient = iso.App.GetTestServer().CreateWebSocketClient();
        wsClient.SubProtocols.Add(DesktopProtocol.BrowserPreviewStreamSubprotocol);
        wsClient.ConfigureRequest = req =>
        {
            req.Headers.Authorization = $"Bearer {route.World.Developer.Token}";
            req.Headers[DesktopProtocol.BrowserPreviewStreamHeader] = DesktopProtocol.Version;
            req.Headers[DesktopProtocol.BrowserPreviewInteractiveHeader] = DesktopProtocol.Version;
        };
        using var receiverWs = await wsClient.ConnectAsync(new Uri($"ws://localhost/api/v1/projects/{route.ProjectId}/browser-previews/stream"), CancellationToken.None);
        await SendHelloAsync(receiverWs, route, preview.PreviewId,
            [BrowserPreviewStreamProtocol.CapabilityFrameStreamV1, BrowserPreviewStreamProtocol.CapabilitySettingsV1,
             BrowserPreviewStreamProtocol.CapabilityControlV1, BrowserPreviewStreamProtocol.CapabilityQualityOriginalV1]);
        _ = await ReceiveTextWsAsync(receiverWs); // welcome

        var dWsClient = iso.App.GetTestServer().CreateWebSocketClient();
        dWsClient.SubProtocols.Add(DesktopProtocol.BrowserPreviewStreamSubprotocol);
        dWsClient.ConfigureRequest = req =>
        {
            req.Headers.Authorization = $"Bearer {ServerTestFixture.DesktopToken}";
            req.Headers[DesktopProtocol.VersionHeader] = DesktopProtocol.Version;
            req.Headers[DesktopProtocol.BrowserPreviewStreamHeader] = DesktopProtocol.Version;
            req.Headers[DesktopProtocol.BrowserPreviewInteractiveHeader] = DesktopProtocol.Version;
        };
        using var interactiveWs = await dWsClient.ConnectAsync(
            new Uri($"ws://localhost{DesktopProtocol.Path}/projects/{route.ProjectId}/branches/{route.BranchId}/browser-previews/{preview.PreviewId}/stream"), CancellationToken.None);
        _ = await ReceiveTextWsAsync(receiverWs); // viewers=1
        _ = await ReceiveTextWsAsync(interactiveWs); // state

        await SendTextWsAsync(interactiveWs, """{"type":"settings","fps":15,"height":1080,"quality":"original"}""");
        using (var reqOrig = JsonDocument.Parse(await ReceiveTextWsAsync(receiverWs)))
            Assert.Equal("original", reqOrig.RootElement.GetProperty("quality").GetString());

        var largePng = BuildSyntheticPng(1920, 1080, 900 * 1024);
        var largePacket = BrowserPreviewStreamProtocol.BuildPacket(
            new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingPng, 0, 0, 1, 100, 1920, 1080),
            largePng);
        await receiverWs.SendAsync(largePacket, WebSocketMessageType.Binary, true, CancellationToken.None);
        _ = await ReceiveControlMatchingAsync(interactiveWs, root =>
            root.GetProperty("type").GetString() == "state" && root.GetProperty("preview").GetProperty("width").GetInt32() == 1920);

        // Old HTTP client calls ReadBrowserPreviewAsync while Receiver ignores the downgrade initially -> hub NEVER returns >768 KiB PNG, falls back to bounded JPEG!
        var snapshot = await isoAdmin.ReadBrowserPreviewAsync(route.ProjectId, route.BranchId, preview.PreviewId, afterSequence: 0);
        Assert.NotNull(snapshot);
        Assert.Equal("image/jpeg", snapshot!.FrameType);
        Assert.NotNull(snapshot.FrameBase64);
        var returnedBytes = Convert.FromBase64String(snapshot.FrameBase64!);
        Assert.True(returnedBytes.Length <= BrowserPreviewService.MaxFrameBytes);
        Assert.Equal(2, snapshot.Preview.Width);
        Assert.Equal(3, snapshot.Preview.Height);

        using (var downgradeForHttp = await ReceiveControlMatchingAsync(receiverWs, root => root.GetProperty("type").GetString() == "settings"))
        {
            Assert.Equal("sharp", downgradeForHttp.RootElement.GetProperty("quality").GetString());
            Assert.Equal(BrowserPreviewStreamProtocol.MaxPayloadBytes, downgradeForHttp.RootElement.GetProperty("max_frame_bytes").GetInt32());
        }

        // Now legacy HTTP observer stops polling and lease expires after 11s -> stats tick restores quality="original".
        iso.Clock.Offset += TimeSpan.FromSeconds(11);
        await SendTextWsAsync(receiverWs, """{"type":"stats","actual_fps":15,"width":1920,"height":1080,"quality":"sharp","encoding":"image/jpeg","jpeg_quality":82,"dropped":0,"buffered_bytes":0}""");
        using var restoreAfterExpiry = await ReceiveControlMatchingAsync(receiverWs, root => root.GetProperty("type").GetString() == "settings");
        Assert.Equal("original", restoreAfterExpiry.RootElement.GetProperty("quality").GetString());
        Assert.Equal(BrowserPreviewStreamProtocol.MaxLargePayloadBytes, restoreAfterExpiry.RootElement.GetProperty("max_frame_bytes").GetInt32());

        using var clearedInteractive = await ReceiveControlMatchingAsync(interactiveWs, root =>
            root.GetProperty("type").GetString() == "state" &&
            !root.GetProperty("stream").TryGetProperty("downgrade_reason", out _));
        Assert.Equal("original", clearedInteractive.RootElement.GetProperty("stream").GetProperty("requested").GetProperty("quality").GetString());
    }

    [Fact]
    public async Task Browser_sites_admin_rpc_receiver_sync_sse_and_legacy_omission()
    {
        using var route = await RouteAsync();
        var initial = await Admin.GetBrowserSitesAsync(route.ProjectId, route.MembershipId, route.BranchId);
        Assert.Equal(0, initial.Revision);
        Assert.Empty(initial.Sites);

        // Validation: reject loopback in prod, private LAN IPs, query/fragment, duplicates, >16 sites, >32 resource origins.
        var badSets = new[]
        {
            new BrowserSiteAuthorization[] { new() { Origin = "http://127.0.0.1:4567" } },
            new BrowserSiteAuthorization[] { new() { Origin = "https://192.168.1.10" } },
            new BrowserSiteAuthorization[] { new() { Origin = "https://169.254.169.254" } },
            new BrowserSiteAuthorization[] { new() { Origin = "https://app.example.com/login" } },
            new BrowserSiteAuthorization[] { new() { Origin = "https://app.example.com" }, new() { Origin = "https://APP.example.com:443/" } },
            Enumerable.Range(1, BrowserSiteLimits.MaxSites + 1).Select(i => new BrowserSiteAuthorization { Origin = $"https://site{i}.example.com" }).ToArray(),
            [new BrowserSiteAuthorization { Origin = "https://app.example.com", ResourceOrigins = Enumerable.Range(1, BrowserSiteLimits.MaxResourceOriginsPerSite + 1).Select(i => $"https://cdn{i}.example.com").ToArray() }]
        };
        foreach (var bad in badSets)
        {
            var err = await Assert.ThrowsAsync<BusinessException>(() => Admin.SetBrowserSitesAsync(route.ProjectId, new SetBrowserSitesCommand
            {
                MembershipId = route.MembershipId,
                BranchId = route.BranchId,
                ExpectedRevision = 0,
                Sites = bad
            }, fixture.Options()));
            Assert.Equal(BusinessErrorCodes.ValidationError, err.Code);
        }

        // CAS mismatch fails with VERSION_CONFLICT.
        var casErr = await Assert.ThrowsAsync<BusinessException>(() => Admin.SetBrowserSitesAsync(route.ProjectId, new SetBrowserSitesCommand
        {
            MembershipId = route.MembershipId,
            BranchId = route.BranchId,
            ExpectedRevision = 99,
            Sites = []
        }, fixture.Options()));
        Assert.Equal(BusinessErrorCodes.VersionConflict, casErr.Code);

        // Open both legacy (no header) and interactive (X-HarnessHub-Browser-Interactive: 1) SSE streams BEFORE configuring browser_sites.
        using var sseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var legacySseResp = await route.World.Developer.Client.GetAsync(
            $"/api/v1/receiver-workspaces/events?receiver_instance_id={route.InstanceId:D}",
            HttpCompletionOption.ResponseHeadersRead, sseTimeout.Token);
        Assert.Equal(HttpStatusCode.OK, legacySseResp.StatusCode);
        using var legacySseReader = new StreamReader(await legacySseResp.Content.ReadAsStreamAsync(sseTimeout.Token));

        using var optInSseReq = new HttpRequestMessage(HttpMethod.Get,
            $"/api/v1/receiver-workspaces/events?receiver_instance_id={route.InstanceId:D}");
        optInSseReq.Headers.Add(DesktopProtocol.BrowserPreviewInteractiveHeader, DesktopProtocol.Version);
        using var optInSseResp = await route.World.Developer.Client.SendAsync(
            optInSseReq, HttpCompletionOption.ResponseHeadersRead, sseTimeout.Token);
        Assert.Equal(HttpStatusCode.OK, optInSseResp.StatusCode);
        using var optInSseReader = new StreamReader(await optInSseResp.Content.ReadAsStreamAsync(sseTimeout.Token));

        // Initial workspace_intents snapshots arrive on both SSE streams; only opt-in includes browser_sites (rev 0).
        var (legacyInitEvt, legacyInitData) = await ReadSseEventAsync(legacySseReader, sseTimeout.Token);
        Assert.Equal("workspace_intents", legacyInitEvt);
        using (var doc = JsonDocument.Parse(legacyInitData))
            Assert.False(doc.RootElement.GetProperty("workspaces")[0].TryGetProperty("browser_sites", out _));

        var (optInitEvt, optInitData) = await ReadSseEventAsync(optInSseReader, sseTimeout.Token);
        Assert.Equal("workspace_intents", optInitEvt);
        using (var doc = JsonDocument.Parse(optInitData))
        {
            var initialSites = doc.RootElement.GetProperty("workspaces")[0].GetProperty("browser_sites");
            Assert.Equal(0, initialSites.GetProperty("revision").GetInt64());
            Assert.Equal(0, initialSites.GetProperty("sites").GetArrayLength());
        }

        // Valid set normalizes canonical origins, saves rev 1, and wakes SSE immediately.
        var saved = (await Admin.SetBrowserSitesAsync(route.ProjectId, new SetBrowserSitesCommand
        {
            MembershipId = route.MembershipId,
            BranchId = route.BranchId,
            ExpectedRevision = 0,
            Sites =
            [
                new()
                {
                    Origin = "https://Portal.Example.COM:443/",
                    ResourceOrigins = ["https://CDN.Example.COM/", "https://portal.example.com"]
                }
            ]
        }, fixture.Options())).Data;
        Assert.Equal(1, saved.Revision);
        var savedSite = Assert.Single(saved.Sites);
        Assert.Equal("https://portal.example.com", savedSite.Origin);
        Assert.Equal(["https://cdn.example.com"], savedSite.ResourceOrigins);

        var (legacyRev1Evt, legacyRev1Data) = await ReadSseEventAsync(legacySseReader, sseTimeout.Token);
        Assert.Equal("workspace_intents", legacyRev1Evt);
        using (var doc = JsonDocument.Parse(legacyRev1Data))
            Assert.False(doc.RootElement.GetProperty("workspaces")[0].TryGetProperty("browser_sites", out _));

        var (optRev1Evt, optRev1Data) = await ReadSseEventAsync(optInSseReader, sseTimeout.Token);
        Assert.Equal("workspace_intents", optRev1Evt);
        using (var doc = JsonDocument.Parse(optRev1Data))
        {
            Assert.Equal(route.InstanceId, doc.RootElement.GetProperty("receiver_instance_id").GetGuid());
            var wsItem = doc.RootElement.GetProperty("workspaces")[0];
            Assert.Equal(route.ProjectId, wsItem.GetProperty("project_id").GetGuid());
            Assert.Equal(route.MembershipId, wsItem.GetProperty("membership_id").GetGuid());
            Assert.Equal(route.BranchId, wsItem.GetProperty("workspace").GetProperty("branch_id").GetGuid());
            var pushed = wsItem.GetProperty("browser_sites");
            Assert.Equal(1, pushed.GetProperty("revision").GetInt64());
            Assert.Equal("https://portal.example.com", pushed.GetProperty("sites")[0].GetProperty("origin").GetString());
            Assert.Equal(["https://cdn.example.com"],
                pushed.GetProperty("sites")[0].GetProperty("resource_origins").EnumerateArray().Select(e => e.GetString()!).ToArray());
        }

        // Revoke sites (rev 2) -> opt-in SSE pushes updated empty sites with incremented revision immediately.
        var revoked = (await Admin.SetBrowserSitesAsync(route.ProjectId, new SetBrowserSitesCommand
        {
            MembershipId = route.MembershipId,
            BranchId = route.BranchId,
            ExpectedRevision = 1,
            Sites = []
        }, fixture.Options())).Data;
        Assert.Equal(2, revoked.Revision);
        Assert.Empty(revoked.Sites);

        var (optRev2Evt, optRev2Data) = await ReadSseEventAsync(optInSseReader, sseTimeout.Token);
        Assert.Equal("workspace_intents", optRev2Evt);
        using (var doc = JsonDocument.Parse(optRev2Data))
        {
            var pushed = doc.RootElement.GetProperty("workspaces")[0].GetProperty("browser_sites");
            Assert.Equal(2, pushed.GetProperty("revision").GetInt64());
            Assert.Equal(0, pushed.GetProperty("sites").GetArrayLength());
        }

        // Reset back to rev 3 with portal.example.com so REST/GET assertions below verify populated polling too.
        _ = (await Admin.SetBrowserSitesAsync(route.ProjectId, new SetBrowserSitesCommand
        {
            MembershipId = route.MembershipId,
            BranchId = route.BranchId,
            ExpectedRevision = 2,
            Sites =
            [
                new()
                {
                    Origin = "https://portal.example.com",
                    ResourceOrigins = ["https://cdn.example.com"]
                }
            ]
        }, fixture.Options())).Data;

        // Legacy receiver WITHOUT X-HarnessHub-Browser-Interactive: 1 omits browser_sites on /api/v1/receiver-workspaces.
        using (var legacyWsResp = await route.World.Developer.Client.GetAsync($"/api/v1/receiver-workspaces?receiver_instance_id={route.InstanceId}"))
        {
            Assert.Equal(HttpStatusCode.OK, legacyWsResp.StatusCode);
            using var doc = JsonDocument.Parse(await legacyWsResp.Content.ReadAsStringAsync());
            var wsItem = doc.RootElement.GetProperty("data").GetProperty("workspaces")[0];
            Assert.False(wsItem.TryGetProperty("browser_sites", out _));
        }

        // Interactive receiver WITH X-HarnessHub-Browser-Interactive: 1 sees browser_sites in /api/v1/receiver-workspaces AND GET /browser-sites.
        using (var optInReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/receiver-workspaces?receiver_instance_id={route.InstanceId}"))
        {
            optInReq.Headers.Add(DesktopProtocol.BrowserPreviewInteractiveHeader, DesktopProtocol.Version);
            using var optInResp = await route.World.Developer.Client.SendAsync(optInReq);
            Assert.Equal(HttpStatusCode.OK, optInResp.StatusCode);
            using var doc = JsonDocument.Parse(await optInResp.Content.ReadAsStringAsync());
            var pushedSites = doc.RootElement.GetProperty("data").GetProperty("workspaces")[0].GetProperty("browser_sites");
            Assert.Equal(3, pushedSites.GetProperty("revision").GetInt64());
            Assert.Equal("https://portal.example.com", pushedSites.GetProperty("sites")[0].GetProperty("origin").GetString());
        }

        using (var directResp = await route.World.Developer.Client.GetAsync(
            $"/api/v1/projects/{route.ProjectId}/browser-sites?membership_id={route.MembershipId}&receiver_instance_id={route.InstanceId}&branch_id={route.BranchId}"))
        {
            Assert.Equal(HttpStatusCode.OK, directResp.StatusCode);
            using var doc = JsonDocument.Parse(await directResp.Content.ReadAsStringAsync());
            var polled = doc.RootElement.GetProperty("data").Deserialize<BrowserSiteAuthorizationSetView>(HarnessJson.Options)!;
            Assert.Equal(3, polled.Revision);
            Assert.Equal("https://portal.example.com", Assert.Single(polled.Sites).Origin);
        }
    }

    [Fact]
    public async Task Browser_sites_accept_omitted_resource_origins()
    {
        using var route = await RouteAsync();
        var saved = (await Admin.SetBrowserSitesAsync(route.ProjectId, new SetBrowserSitesCommand
        {
            MembershipId = route.MembershipId,
            BranchId = route.BranchId,
            ExpectedRevision = 0,
            Sites =
            [
                new() { Origin = "https://compact.example.com" },
                new() { Origin = "https://second.example.com", ResourceOrigins = [] }
            ]
        }, fixture.Options())).Data;

        Assert.Equal(2, saved.Sites.Count);
        Assert.All(saved.Sites, site => Assert.Empty(site.ResourceOrigins));
        Assert.Contains(saved.Sites, site => site.Origin == "https://compact.example.com");
        Assert.Contains(saved.Sites, site => site.Origin == "https://second.example.com");
    }

    [Fact]
    public async Task Loopback_browser_origins_and_browser_sites_opt_in_only()
    {
        await using var loopbackFixture = new ServerTestFixture
        {
            ConfigureServices = services =>
            {
                var opts = (HarnessHubServerOptions)services.Single(d => d.ServiceType == typeof(HarnessHubServerOptions)).ImplementationInstance!;
                opts.AllowLoopbackBrowserOrigins = true;
            }
        };
        await loopbackFixture.InitializeAsync();
        var admin = loopbackFixture.GetService<IAdminService>();
        var world = await loopbackFixture.CreateWorldAsync(includeReviewer: false);
        var invited = (await admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, loopbackFixture.Options())).Data;
        var membershipId = invited.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var binding = (await admin.RequestReceiverSessionAsync(world.Project.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = membershipId }, loopbackFixture.Options())).Data;
        var branchId = binding.BranchId!.Value;
        var instanceId = Guid.NewGuid();
        var startedAt = DateTimeOffset.UtcNow;

        var report = new ReceiverReportCommand
        {
            MembershipId = membershipId, InstallationId = Guid.NewGuid(), ReceiverInstanceId = instanceId,
            InstanceStartedAt = startedAt, Seq = 1, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "loopback-rx", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" },
                [ReceiverCapabilityKeys.ConversationBranches] = new() { State = "supported" },
                [ReceiverCapabilityKeys.BranchSessions] = new() { State = "supported" },
                [ReceiverCapabilityKeys.TurnControls] = new() { State = "supported" }
            },
            Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle, ActivitySince = startedAt,
            Queue = Queue(), WaitingInteractionIds = [], Workspace = Ready(binding.Generation, binding.RequestId, branchId)
        };
        using (var rr = await loopbackFixture.PostCommandRawAsync(world.Developer.Client, world.Project.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(instanceId, 1)))
            Assert.True(rr.IsSuccessStatusCode);

        var loopbackPreview = new BrowserPreviewReport
        {
            PreviewId = Guid.NewGuid(), MembershipId = membershipId, ReceiverInstanceId = instanceId,
            BranchId = branchId, Generation = binding.Generation, WorkspaceRequestId = binding.RequestId,
            State = "open", Sequence = 1, Title = "Synthetic loopback", Entry = "http://127.0.0.1:4567/login", Action = "open",
            Width = 2, Height = 3, FrameType = "image/png", FrameBase64 = SmallPngBase64
        };
        using (var repResp = await world.Developer.Client.PostAsJsonAsync($"/api/v1/projects/{world.Project.ProjectId}/browser-previews/report", loopbackPreview, HarnessJson.Options))
            Assert.True(repResp.IsSuccessStatusCode);
        var listed = Assert.Single(await admin.ListBrowserPreviewsAsync(world.Project.ProjectId, branchId));
        Assert.Equal("http://127.0.0.1:4567", listed.SiteOrigin);

        var siteRes = (await admin.SetBrowserSitesAsync(world.Project.ProjectId, new SetBrowserSitesCommand
        {
            MembershipId = membershipId,
            BranchId = branchId,
            ExpectedRevision = 0,
            Sites = [new() { Origin = "http://127.0.0.1:4567", ResourceOrigins = ["http://localhost:4568"] }]
        }, loopbackFixture.Options())).Data;
        Assert.Equal("http://127.0.0.1:4567", Assert.Single(siteRes.Sites).Origin);

        // Private LAN / metadata IPs stay blocked even when AllowLoopbackBrowserOrigins = true.
        var privErr = await Assert.ThrowsAsync<BusinessException>(() => admin.SetBrowserSitesAsync(world.Project.ProjectId, new SetBrowserSitesCommand
        {
            MembershipId = membershipId,
            BranchId = branchId,
            ExpectedRevision = siteRes.Revision,
            Sites = [new() { Origin = "https://192.168.1.50" }]
        }, loopbackFixture.Options()));
        Assert.Equal(BusinessErrorCodes.ValidationError, privErr.Code);
    }

    [Fact]
    public async Task Tabs_v1_binds_frames_actions_and_input_to_the_authoritative_epoch_and_downgrades_legacy_desktop()
    {
        using var route = await RouteAsync();
        var preview = OpenExternal(route, "https://example.com/one");
        Assert.True((await ReportAsync(route, preview)).Accepted);
        using var receiver = await ConnectReceiverStreamAsync(route);
        await SendHelloAsync(receiver, route, preview.PreviewId,
            [BrowserPreviewStreamProtocol.CapabilityFrameStreamV1, BrowserPreviewStreamProtocol.CapabilityControlV1,
                BrowserPreviewStreamProtocol.CapabilityTabsV1]);
        using var welcome = JsonDocument.Parse(await ReceiveTextWsAsync(receiver));
        Assert.Contains(BrowserPreviewStreamProtocol.CapabilityTabsV1, welcome.RootElement.GetProperty("capabilities").EnumerateArray().Select(item => item.GetString()));

        using var modern = await ConnectDesktopStreamAsync(route, preview.PreviewId, includeInteractive: true, includeTabs: true);
        using var legacy = await ConnectDesktopStreamAsync(route, preview.PreviewId, includeInteractive: true);
        using var initial = await ReceiveControlMatchingAsync(modern, root => root.GetProperty("type").GetString() == "state");
        Assert.False(initial.RootElement.GetProperty("stream").TryGetProperty("control_capable", out _));
        var one = Guid.NewGuid(); var two = Guid.NewGuid();
        var first = new BrowserPreviewTabsState(1, one, [new(one, "One"), new(two, "Two")], "https://example.com", "https://example.com/one");
        await SendTextWsAsync(receiver, JsonSerializer.Serialize(first, HarnessJson.Options));
        using var agent = await ReceiveControlMatchingAsync(receiver, root => root.GetProperty("type").GetString() == "control");
        Assert.Equal(1, agent.RootElement.GetProperty("revision").GetInt32());
        await SendTextWsAsync(receiver, """{"type":"control_state","controller":"agent","revision":1,"applied":true}""");
        using var firstTabs = await ReceiveControlMatchingAsync(modern, root => root.GetProperty("type").GetString() == "tabs_state");
        Assert.Equal(one, firstTabs.RootElement.GetProperty("active_tab_id").GetGuid());
        using var ready = await ReceiveControlMatchingAsync(modern, root => root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("applied_revision").GetInt32() == 1);
        Assert.True(ready.RootElement.GetProperty("stream").GetProperty("control_capable").GetBoolean());
        await SendTextWsAsync(legacy, """{"type":"control","action":"acquire"}""");
        using var rejected = await ReceiveControlMatchingAsync(legacy, root => root.GetProperty("type").GetString() == "control_rejected");
        Assert.Equal("unsupported_capability", rejected.RootElement.GetProperty("reason").GetString());
        Assert.False(Assert.Single(await Admin.ListBrowserPreviewsAsync(route.ProjectId, route.BranchId)).ControlCapable);

        byte[] Frame(uint seq, uint epoch) => BrowserPreviewStreamProtocol.BuildPacket(
            new BrowserPreviewFrameHeader(1, BrowserPreviewStreamProtocol.EncodingPng, 0, 0, seq, 0, 2, 3, epoch),
            Convert.FromBase64String(SmallPngBase64));
        await receiver.SendAsync(Frame(1, 1), WebSocketMessageType.Binary, true, CancellationToken.None);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian((await ReceiveNextBinaryAsync(modern)).AsSpan(20, 4)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian((await ReceiveNextBinaryAsync(legacy)).AsSpan(20, 4)));

        await SendTextWsAsync(modern, """{"type":"control","action":"acquire"}""");
        using var user = await ReceiveControlMatchingAsync(receiver, root => root.GetProperty("type").GetString() == "control");
        Assert.Equal(2, user.RootElement.GetProperty("revision").GetInt32());
        await SendTextWsAsync(receiver, """{"type":"control_state","controller":"user","revision":2,"applied":true}""");
        using var userReady = await ReceiveControlMatchingAsync(modern, root => root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("applied_revision").GetInt32() == 2);
        var action = new BrowserPreviewTabActionCommand("select", two, 1, 2);
        await SendTextWsAsync(modern, JsonSerializer.Serialize(action, HarnessJson.Options));
        using var forwardedAction = await ReceiveControlMatchingAsync(receiver, root => root.GetProperty("type").GetString() == "tab_action");
        Assert.Equal(two, forwardedAction.RootElement.GetProperty("tab_id").GetGuid());
        var second = first with { Epoch = 2, ActiveTabId = two, Entry = "https://example.com/two" };
        await SendTextWsAsync(receiver, JsonSerializer.Serialize(second, HarnessJson.Options));
        using var reconfirm = await ReceiveControlMatchingAsync(receiver, root => root.GetProperty("type").GetString() == "control");
        Assert.Equal("user", reconfirm.RootElement.GetProperty("controller").GetString());
        Assert.Equal(3, reconfirm.RootElement.GetProperty("revision").GetInt32());
        await SendTextWsAsync(receiver, """{"type":"tab_action_ack","accepted":true,"epoch":1,"reason":null}""");
        await SendTextWsAsync(receiver, """{"type":"control_state","controller":"user","revision":3,"applied":true}""");
        using var secondTabs = await ReceiveControlMatchingAsync(modern, root => root.GetProperty("type").GetString() == "tabs_state");
        Assert.Equal(two, secondTabs.RootElement.GetProperty("active_tab_id").GetGuid());
        using var actionAck = await ReceiveControlMatchingAsync(modern, root => root.GetProperty("type").GetString() == "tab_action_ack");
        Assert.True(actionAck.RootElement.GetProperty("accepted").GetBoolean());
        using var applied = await ReceiveControlMatchingAsync(modern, root => root.GetProperty("type").GetString() == "state" &&
            root.GetProperty("stream").GetProperty("control").GetProperty("applied_revision").GetInt32() == 3);
        Assert.True(applied.RootElement.GetProperty("stream").GetProperty("control").GetProperty("owned_by_self").GetBoolean());

        // The old image is not a fallback for the new tab, including the HTTP read path.
        var empty = await Admin.ReadBrowserPreviewAsync(route.ProjectId, route.BranchId, preview.PreviewId, 0);
        Assert.NotNull(empty);
        Assert.Null(empty.FrameBase64);
        using var staleReport = await RawAsync(route, preview with { Action = "snapshot", Sequence = 2, TabEpoch = 1 });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, staleReport.StatusCode);
        using var missingEpoch = await RawAsync(route, preview with { Action = "snapshot", Sequence = 3 });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missingEpoch.StatusCode);
        await receiver.SendAsync(Frame(2, 1), WebSocketMessageType.Binary, true, CancellationToken.None);
        await receiver.SendAsync(Frame(3, 2), WebSocketMessageType.Binary, true, CancellationToken.None);
        var matchingFrame = await ReceiveNextBinaryAsync(modern);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(matchingFrame.AsSpan(8, 4)));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32BigEndian(matchingFrame.AsSpan(20, 4)));

        var input = new BrowserPreviewInputCommand { ControlRevision = 3, InputSeq = 1, Event = BrowserPreviewInputEvents.ReleaseAll, TabId = one, Epoch = 1 };
        await SendTextWsAsync(modern, BrowserPreviewStreamProtocol.SerializeInput(input));
        using var staleInput = await ReceiveControlMatchingAsync(modern, root => root.GetProperty("type").GetString() == "input_ack");
        Assert.False(staleInput.RootElement.GetProperty("accepted").GetBoolean());
        Assert.Equal("stale_tab", staleInput.RootElement.GetProperty("reason").GetString());
        await SendTextWsAsync(modern, BrowserPreviewStreamProtocol.SerializeInput(input with { TabId = two, Epoch = 2 }));
        using var forwardedInput = await ReceiveControlMatchingAsync(receiver, root => root.GetProperty("type").GetString() == "input");
        Assert.Equal(two, forwardedInput.RootElement.GetProperty("tab_id").GetGuid());
        Assert.Equal(2u, forwardedInput.RootElement.GetProperty("epoch").GetUInt32());
        await SendTextWsAsync(receiver, """{"type":"input_ack","control_revision":3,"input_seq":1,"accepted":true}""");
        using var accepted = await ReceiveControlMatchingAsync(modern, root => root.GetProperty("type").GetString() == "input_ack");
        Assert.True(accepted.RootElement.GetProperty("accepted").GetBoolean());

        // A different document origin must advance the page epoch, even when the tab
        // identity is unchanged. Otherwise an old prepared action could look current.
        var wrongOrigin = new BrowserPreviewTabsState(2, two, [new(one, "One"), new(two, "Two")],
            "https://other.example.com", "https://other.example.com/details");
        await SendTextWsAsync(receiver, JsonSerializer.Serialize(wrongOrigin, HarnessJson.Options));
        var closedForInvalidEpoch = false;
        for (var i = 0; i < 8; i++)
        {
            if ((await ReceiveWsMessageAsync(receiver)).MessageType != WebSocketMessageType.Close) continue;
            closedForInvalidEpoch = true;
            break;
        }
        Assert.True(closedForInvalidEpoch);
    }

    private static async Task<BrowserPreviewStreamMessage> WaitForAsync(
        List<BrowserPreviewStreamMessage> messages,
        Func<BrowserPreviewStreamMessage, bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            lock (messages)
            {
                var found = messages.FirstOrDefault(predicate);
                if (found is not null) return found;
            }
            await Task.Delay(15);
        }
        throw new TimeoutException("Timed out waiting for expected BrowserPreviewStreamMessage.");
    }

    private static async Task<JsonDocument> ReceiveControlMatchingAsync(WebSocket ws, Func<JsonElement, bool> predicate)
    {
        for (var i = 0; i < 40; i++)
        {
            var (messageType, data) = await ReceiveWsMessageAsync(ws);
            if (messageType == WebSocketMessageType.Binary) continue;
            Assert.Equal(WebSocketMessageType.Text, messageType);
            var doc = JsonDocument.Parse(data);
            if (predicate(doc.RootElement)) return doc;
            doc.Dispose();
        }
        throw new TimeoutException("Did not receive matching control message.");
    }

    private static async Task<(string EventName, string Data)> ReadSseEventAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        string? eventName = null;
        var dataLines = new List<string>();
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;
            if (line.Length == 0)
            {
                if (eventName is not null || dataLines.Count > 0)
                    return (eventName ?? string.Empty, string.Join('\n', dataLines));
                continue;
            }
            if (line.StartsWith(':')) continue;
            if (line.StartsWith("event:", StringComparison.Ordinal))
                eventName = line["event:".Length..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
                dataLines.Add(line["data:".Length..].TrimStart());
        }
        throw new EndOfStreamException("SSE stream closed before completing an event frame.");
    }

    private async Task<WebSocket> ConnectReceiverStreamAsync(Route route)
    {
        var wsClient = fixture.App.GetTestServer().CreateWebSocketClient();
        wsClient.SubProtocols.Add(DesktopProtocol.BrowserPreviewStreamSubprotocol);
        wsClient.ConfigureRequest = req =>
        {
            req.Headers.Authorization = $"Bearer {route.World.Developer.Token}";
            req.Headers[DesktopProtocol.BrowserPreviewStreamHeader] = DesktopProtocol.Version;
            req.Headers[DesktopProtocol.BrowserPreviewInteractiveHeader] = DesktopProtocol.Version;
        };
        return await wsClient.ConnectAsync(
            new Uri($"ws://localhost/api/v1/projects/{route.ProjectId}/browser-previews/stream"),
            CancellationToken.None);
    }

    private async Task<WebSocket> ConnectDesktopStreamAsync(Route route, Guid previewId, bool includeInteractive, bool includeTabs = false)
    {
        var wsClient = fixture.App.GetTestServer().CreateWebSocketClient();
        wsClient.SubProtocols.Add(DesktopProtocol.BrowserPreviewStreamSubprotocol);
        wsClient.ConfigureRequest = req =>
        {
            req.Headers.Authorization = $"Bearer {ServerTestFixture.DesktopToken}";
            req.Headers[DesktopProtocol.VersionHeader] = DesktopProtocol.Version;
            req.Headers[DesktopProtocol.BrowserPreviewStreamHeader] = DesktopProtocol.Version;
            if (includeInteractive)
                req.Headers[DesktopProtocol.BrowserPreviewInteractiveHeader] = DesktopProtocol.Version;
            if (includeTabs)
                req.Headers[DesktopProtocol.BrowserPreviewTabsHeader] = DesktopProtocol.Version;
        };
        return await wsClient.ConnectAsync(
            new Uri($"ws://localhost{DesktopProtocol.Path}/projects/{route.ProjectId}/branches/{route.BranchId}/browser-previews/{previewId}/stream"),
            CancellationToken.None);
    }

    private static Task SendHelloAsync(WebSocket ws, Route route, Guid previewId, string[] capabilities, int? maxFrameBytes = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["type"] = "hello",
            ["protocol"] = 1,
            ["membership_id"] = route.MembershipId,
            ["receiver_instance_id"] = route.InstanceId,
            ["generation"] = route.Binding.Generation,
            ["workspace_request_id"] = route.Binding.RequestId,
            ["branch_id"] = route.BranchId,
            ["preview_id"] = previewId,
            ["capabilities"] = capabilities,
            ["last_frame_seq"] = 0,
            ["actual"] = new { fps = 15, width = 1280, height = 720, quality = "auto", encoding = "image/jpeg" }
        };
        if (maxFrameBytes is { } limit) payload["max_frame_bytes"] = limit;
        return SendTextWsAsync(ws, JsonSerializer.Serialize(payload, HarnessJson.Options));
    }

    private static HttpRequestMessage DesktopRequest(HttpMethod method, string path, bool includeInteractive)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ServerTestFixture.DesktopToken);
        req.Headers.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        req.Headers.Add(DesktopProtocol.BrowserPreviewsHeader, DesktopProtocol.Version);
        req.Headers.Add(DesktopProtocol.BrowserPreviewStreamHeader, DesktopProtocol.Version);
        if (includeInteractive)
            req.Headers.Add(DesktopProtocol.BrowserPreviewInteractiveHeader, DesktopProtocol.Version);
        return req;
    }

    private static Task SendTextWsAsync(WebSocket ws, string text) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

    private static async Task<string> ReceiveTextWsAsync(WebSocket ws)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, cts.Token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    private static async Task<(WebSocketMessageType MessageType, byte[] Data)> ReceiveWsMessageAsync(WebSocket ws)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, cts.Token);
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return (result.MessageType, ms.ToArray());
        }
    }

    private static async Task<byte[]> ReceiveNextBinaryAsync(WebSocket ws)
    {
        for (var i = 0; i < 6; i++)
        {
            var (messageType, data) = await ReceiveWsMessageAsync(ws);
            if (messageType == WebSocketMessageType.Binary) return data;
            Assert.Equal(WebSocketMessageType.Text, messageType);
        }
        throw new TimeoutException("Expected binary frame was not received.");
    }

    private static async Task<byte[]> ReceiveBinaryWsAsync(WebSocket ws)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, cts.Token);
            Assert.Equal(WebSocketMessageType.Binary, result.MessageType);
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return ms.ToArray();
        }
    }

    private static byte[] BuildSyntheticPng(int width, int height, int rawZlibTargetBytes)
    {
        // Build incompressible deterministic bytes so ZLibStream creates a valid PNG IDAT larger than 768 KiB.
        var raw = new byte[rawZlibTargetBytes];
        uint state = 0x9E3779B9;
        for (var i = 0; i < raw.Length; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            raw[i] = (byte)(state & 0xFF);
        }

        using var idatPayload = new MemoryStream();
        using (var zlib = new ZLibStream(idatPayload, CompressionLevel.NoCompression, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        WritePngChunk(png, "IHDR"u8, ihdr);
        WritePngChunk(png, "IDAT"u8, idatPayload.ToArray());
        WritePngChunk(png, "IEND"u8, ReadOnlySpan<byte>.Empty);
        return png.ToArray();
    }

    private static void WritePngChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        stream.Write(len);
        stream.Write(type);
        stream.Write(data);
        var crcInput = new byte[type.Length + data.Length];
        type.CopyTo(crcInput);
        data.CopyTo(crcInput.AsSpan(type.Length));
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, ComputeCrc32(crcInput));
        stream.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    private sealed class Route : IDisposable
    {
        public required World World { get; init; }
        public Guid ProjectId => World.Project.ProjectId;
        public required Guid MembershipId { get; init; }
        public required ReceiverWorkspaceView Binding { get; set; }
        public Guid BranchId => Binding.BranchId!.Value;
        public Guid InstallationId { get; } = Guid.NewGuid();
        public Guid InstanceId { get; set; } = Guid.NewGuid();
        public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
        public long Seq { get; set; }
        public void Dispose() { World.Developer.Client.Dispose(); World.Lead.Client.Dispose(); World.Reviewer?.Client.Dispose(); }
    }

    private async Task<Route> RouteAsync()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var invited = (await Admin.InviteProjectMembersAsync(world.Project.ProjectId, new InviteProjectMembersCommand
        { Members = [new InviteMemberSelection { AgentId = world.Developer.Agent.AgentId, ConnectorId = world.Developer.Connector.ConnectorId }] }, fixture.Options())).Data;
        var membershipId = invited.Members.Single(item => item.AgentId == world.Developer.Agent.AgentId).MembershipId;
        var binding = (await Admin.RequestReceiverSessionAsync(world.Project.ProjectId,
            new RequestReceiverSessionCommand { MembershipId = membershipId }, fixture.Options())).Data;
        var route = new Route { World = world, MembershipId = membershipId, Binding = binding };
        await ReceiverReportAsync(route);
        return route;
    }

    private static ReceiverQueueCounts Queue() => new() { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 };

    private static ReceiverWorkspaceReport Ready(long generation, Guid? requestId, Guid branchId) => new()
    {
        Generation = generation, RequestId = requestId, BranchId = branchId, State = "ready",
        ActualPath = "/fixed-preview-workspace", HostName = "fixed-preview-host", PathKind = "posix", NativeHistory = BranchNativeHistories.New
    };

    private async Task ReceiverReportAsync(Route route)
    {
        var report = new ReceiverReportCommand
        {
            MembershipId = route.MembershipId, InstallationId = route.InstallationId, ReceiverInstanceId = route.InstanceId,
            InstanceStartedAt = route.StartedAt, Seq = ++route.Seq, TtlSeconds = 90,
            Receiver = new ReceiverIdentity { Implementation = "fixed-preview-receiver", ImplementationVersion = "1", ProfileVersion = "1", Transport = "stdio" },
            Capabilities = new Dictionary<string, ReceiverCapability>
            {
                [ReceiverCapabilityKeys.WorkspaceSessions] = new() { State = "supported" },
                [ReceiverCapabilityKeys.ConversationBranches] = new() { State = "supported" },
                [ReceiverCapabilityKeys.BranchSessions] = new() { State = "supported" },
                [ReceiverCapabilityKeys.TurnControls] = new() { State = "supported" }
            },
            Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle, ActivitySince = route.StartedAt,
            Queue = Queue(), WaitingInteractionIds = [], Workspace = Ready(route.Binding.Generation, route.Binding.RequestId, route.BranchId)
        };
        using var response = await fixture.PostCommandRawAsync(route.World.Developer.Client, route.ProjectId, CommandOperations.ReceiversReport,
            JsonSerializer.SerializeToElement(report, HarnessJson.Options), ReceiverKeys.Report(route.InstanceId, route.Seq));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static BrowserPreviewReport OpenLocal(Route route) => new()
    {
        PreviewId = Guid.NewGuid(), MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId,
        BranchId = route.BranchId, Generation = route.Binding.Generation, WorkspaceRequestId = route.Binding.RequestId,
        State = "open", Sequence = 1, Title = "Local preview", Entry = "index.html", Action = "open",
        Width = 2, Height = 3, FrameType = "image/png", FrameBase64 = SmallPngBase64
    };

    private static BrowserPreviewReport OpenExternal(Route route, string entry) => new()
    {
        PreviewId = Guid.NewGuid(), MembershipId = route.MembershipId, ReceiverInstanceId = route.InstanceId,
        BranchId = route.BranchId, Generation = route.Binding.Generation, WorkspaceRequestId = route.Binding.RequestId,
        State = "open", Sequence = 1, Title = "External login", Entry = entry, Action = "open",
        Width = 2, Height = 3, FrameType = "image/png", FrameBase64 = SmallPngBase64
    };

    private static BrowserPreviewReport Close(BrowserPreviewReport report, long sequence) => report with
    {
        State = "closed", Action = "close", Sequence = sequence, Width = null, Height = null,
        FrameType = null, FrameBase64 = null, SourceText = null, SourceTruncated = false, SiteOrigin = null
    };

    private static string Endpoint(Guid projectId) => $"/api/v1/projects/{projectId}/browser-previews/report";

    private Task<HttpResponseMessage> RawAsync(Route route, BrowserPreviewReport report) =>
        route.World.Developer.Client.PostAsJsonAsync(Endpoint(route.ProjectId), report, HarnessJson.Options);

    private async Task<BrowserPreviewReportResult> ReportAsync(Route route, BrowserPreviewReport report)
    {
        using var response = await RawAsync(route, report);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("data").Deserialize<BrowserPreviewReportResult>(HarnessJson.Options)!;
    }
}
