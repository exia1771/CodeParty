using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Attachments;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Attachments;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class AttachmentUploadTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a6p8AAAAASUVORK5CYII=");

    [Fact]
    public async Task Twelve_full_size_files_are_resumable_and_published_once_in_order()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var url = Url(project);
        var client = world.Lead.Client;
        var key = "act:synthetic-" + Guid.NewGuid().ToString("N") + ":1";
        var buffer = new byte[BusinessLimits.MaxAttachmentBytes];
        var items = Enumerable.Range(0, 12).Select(index =>
        {
            Fill(buffer, index);
            return Item($"upload-{index}.{(index < 6 ? "png" : "txt")}", buffer);
        }).ToArray();
        var request = new BeginAttachmentUploadRequest { ClientMessageId = key, Items = items };
        using (var tooMany = await Post(client, url, request with { Items = [.. items, items[0]] }))
            await AssertError(tooMany, HttpStatusCode.UnprocessableEntity, BusinessErrorCodes.ValidationError);

        var upload = await Begin(client, url, request);
        var commit = Commit(request, world.Developer.Agent.AgentId);
        var location = url + "/" + upload.UploadId;
        using (var early = await Post(client, location + "/commit", commit, key))
            await AssertError(early, HttpStatusCode.Conflict, BusinessErrorCodes.AttachmentUploadIncomplete);
        await AssertMessageEvents(project, 0);

        Fill(buffer, 0);
        const int prefix = 256 * 1024;
        using (var partial = await Put(client, location, 0, buffer, 0, prefix, true))
            Assert.Equal(prefix, (await ReadData<AttachmentUploadItemView>(partial)).ReceivedBytes);
        var resumed = await Begin(client, url, request);
        Assert.Equal(upload.UploadId, resumed.UploadId);
        Assert.Equal(prefix, resumed.Items[0].ReceivedBytes);
        using (var staleOffset = await Put(client, location, 0, buffer, 0, prefix, true))
        {
            var error = await AssertError(staleOffset, HttpStatusCode.Conflict, BusinessErrorCodes.AttachmentUploadOffset);
            Assert.Equal(prefix, error.GetProperty("details").GetProperty("received_bytes").GetInt64());
        }
        using (var final = await Put(client, location, 0, buffer, prefix, buffer.Length - prefix, true))
            Assert.Equal("ready", (await ReadData<AttachmentUploadItemView>(final)).State);
        for (var index = 1; index < items.Length; index++)
        {
            Fill(buffer, index);
            using var uploaded = await Put(client, location, index, buffer, 0, buffer.Length);
            var state = await ReadData<AttachmentUploadItemView>(uploaded);
            Assert.Equal("ready", state.State);
            Assert.Equal(buffer.Length, state.ReceivedBytes);
        }
        await AssertMessageEvents(project, 0);

        using var sent = await Post(client, location + "/commit", commit, key);
        var result = await Read<CommandResult<SendMessageResult>>(sent);
        using var replayed = await Post(client, location + "/commit", commit, key);
        var replay = await Read<CommandResult<SendMessageResult>>(replayed);
        Assert.Equal(result, replay);
        await AssertMessageEvents(project, 1);
        var completed = await Begin(client, url, request);
        Assert.Equal(upload.UploadId, completed.UploadId);
        Assert.All(completed.Items, item => Assert.Equal("ready", item.State));
        Assert.Empty(Directory.EnumerateFiles(
            Path.Combine(fixture.DataDirectory, "attachment-uploads", upload.UploadId.ToString("N")), "*.ready"));

        var message = await fixture.GetService<IQueryService>().GetMessageAsync(project, result.Data.MessageId);
        Assert.Equal(items.Select(item => item.Name), message.Attachments.Select(item => item.Name));
        Assert.Equal(6, message.Attachments.Count(item => item.Kind == "image"));
        for (var index = 0; index < items.Length; index++)
        {
            var attachment = message.Attachments[index];
            using var download = await world.Developer.Client.GetAsync(
                $"/api/v1/projects/{project}/messages/{message.MessageId}/attachments/{attachment.AttachmentId}",
                HttpCompletionOption.ResponseHeadersRead);
            download.EnsureSuccessStatusCode();
            await using var bytes = await download.Content.ReadAsStreamAsync();
            Assert.Equal(items[index].Sha256, Convert.ToHexStringLower(await SHA256.HashDataAsync(bytes)));
        }
    }

    [Fact]
    public async Task Uploads_are_scoped_and_recover_from_bad_bytes_cancellation_and_expiry()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var client = world.Lead.Client;
        byte[] expected = [11, 22, 33, 44];
        var request = new BeginAttachmentUploadRequest
        {
            ClientMessageId = Guid.NewGuid().ToString("N"),
            Items = [Item("check.txt", expected)]
        };
        var url = Url(project);
        var upload = await Begin(client, url, request);
        var location = url + "/" + upload.UploadId;
        using (var denied = await Put(world.Developer.Client, location, 0, expected, 0, expected.Length))
            await AssertError(denied, HttpStatusCode.NotFound, BusinessErrorCodes.NotFound);
        using (var wrong = await Put(client, location, 0, [44, 33, 22, 11], 0, expected.Length))
            await AssertError(wrong, HttpStatusCode.UnprocessableEntity, BusinessErrorCodes.AttachmentContentMismatch);
        Assert.Equal(0, Assert.Single((await Begin(client, url, request)).Items).ReceivedBytes);
        using (var partial = await Put(client, location, 0, expected, 0, 2, true))
            Assert.Equal(2, (await ReadData<AttachmentUploadItemView>(partial)).ReceivedBytes);
        using (var cancelled = await client.DeleteAsync(location))
            cancelled.EnsureSuccessStatusCode();
        using (var cancelledReplay = await Post(client, url, request))
            await AssertError(cancelledReplay, HttpStatusCode.Gone, BusinessErrorCodes.AttachmentUploadExpired);

        var expiring = request with { ClientMessageId = Guid.NewGuid().ToString("N") };
        var second = await Begin(client, url, expiring);
        using (var ready = await Put(client, url + "/" + second.UploadId, 0, expected, 0, expected.Length))
            Assert.Equal("ready", (await ReadData<AttachmentUploadItemView>(ready)).State);
        try
        {
            fixture.Clock.Offset = TimeSpan.FromHours(2);
            await fixture.GetService<AttachmentUploadService>().SweepAsync(CancellationToken.None);
            using var expired = await Post(client, url, expiring);
            await AssertError(expired, HttpStatusCode.Gone, BusinessErrorCodes.AttachmentUploadExpired);
        }
        finally { fixture.Clock.Offset = TimeSpan.Zero; }
        await AssertMessageEvents(project, 0);
        Assert.Empty(Directory.EnumerateFiles(
            Path.Combine(fixture.DataDirectory, "attachment-uploads", second.UploadId.ToString("N")), "*.ready"));
    }

    [Fact]
    public async Task Desktop_capability_is_opt_in_and_upload_cannot_follow_a_branch_switch()
    {
        using var desktop = fixture.CreateClient(ServerTestFixture.DesktopToken);
        desktop.DefaultRequestHeaders.Add(DesktopProtocol.VersionHeader, DesktopProtocol.Version);
        using (var original = await desktop.GetAsync("/desktop/v1/connection"))
        {
            var meta = (await Read<JsonElement>(original)).GetProperty("meta");
            Assert.False(meta.GetProperty("entries").TryGetProperty("attachment_staging", out _));
            Assert.False(meta.GetProperty("limits").TryGetProperty("staged_total_bytes", out _));
        }
        desktop.DefaultRequestHeaders.Add(AttachmentUploadProtocol.Header, AttachmentUploadProtocol.Version);
        using (var supported = await desktop.GetAsync("/desktop/v1/connection"))
        {
            var info = await Read<DesktopProbeResult>(supported);
            Assert.True(info.Meta.Entries.AttachmentStaging);
            Assert.Equal(120 * 1024 * 1024, info.Meta.Limits.StagedTotalBytes);
        }

        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var project = world.Project.ProjectId;
        var url = Url(project, desktop: true);
        byte[] bytes = [10, 20, 30, 40, 50];
        var key = Guid.NewGuid().ToString("N");
        var begin = new BeginAttachmentUploadRequest { ClientMessageId = key, Items = [Item("branch.txt", bytes)] };
        var upload = await Begin(desktop, url, begin);
        var location = url + "/" + upload.UploadId;
        using (var sent = await Put(desktop, location, 0, bytes, 0, bytes.Length))
            Assert.Equal("ready", (await ReadData<AttachmentUploadItemView>(sent)).State);

        var before = await fixture.GetService<IQueryService>().GetConversationBranchesAsync(project);
        await fixture.GetService<IAdminService>().CreateConversationBranchAsync(project,
            new CreateConversationBranchCommand
            {
                ExpectedActiveBranchId = before.ActiveBranchId,
                ExpectedBranchRevision = before.BranchRevision
            }, fixture.Options());
        using var stale = await Post(desktop, location + "/commit", Commit(begin), "msg-" + key);
        await AssertError(stale, HttpStatusCode.Conflict, BusinessErrorCodes.BranchConflict);
        await AssertMessageEvents(project, 0);
    }

    private async Task AssertMessageEvents(Guid project, int expected)
    {
        await using var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None);
        Assert.Equal(expected, session.QueryNoTracking<EventRecord>()
            .Count(record => record.ProjectId == project && record.Type == "message.created"));
    }

    private static void Fill(byte[] buffer, int index)
    {
        Array.Fill(buffer, (byte)(index + 32));
        if (index < 6) Png.CopyTo(buffer, 0);
    }

    private static string Url(Guid project, bool desktop = false) =>
        $"/{(desktop ? "desktop" : "api")}/v1/projects/{project}/attachment-uploads";

    private static AttachmentUploadItemRequest Item(string name, byte[] bytes) => new()
    {
        Name = name, ByteSize = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
        MediaType = name.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : "text/plain"
    };

    private static AttachmentUploadCommitRequest Commit(BeginAttachmentUploadRequest begin, Guid? mention = null) => new()
    {
        Message = new SendMessageCommand
        {
            ClientMessageId = begin.ClientMessageId, Body = "Synthetic upload batch", Mentions = mention is { } id ? [id] : null
        },
        Items = begin.Items.Select((item, index) => new AttachmentUploadCommitItem { Index = index, Sha256 = item.Sha256 }).ToArray()
    };

    private static async Task<AttachmentUploadView> Begin(HttpClient client, string url, BeginAttachmentUploadRequest begin)
    {
        using var response = await Post(client, url, begin);
        return await ReadData<AttachmentUploadView>(response);
    }

    private static async Task<HttpResponseMessage> Post(HttpClient client, string url, object body, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body, options: HarnessJson.Options)
        };
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> Put(HttpClient client, string url, int index, byte[] bytes,
        int offset, int length, bool partial = false)
    {
        using var content = new ByteArrayContent(bytes, offset, length);
        content.Headers.ContentLength = length;
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (partial) content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + length - 1, bytes.Length);
        return await client.PutAsync($"{url}/items/{index}", content);
    }

    private static async Task<T> Read<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonSerializer.Deserialize<T>(body, HarnessJson.Options)!;
    }

    private static async Task<T> ReadData<T>(HttpResponseMessage response) =>
        (await Read<JsonElement>(response)).GetProperty("data").Deserialize<T>(HarnessJson.Options)!;

    private static async Task<JsonElement> AssertError(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"Expected {(int)status}, got {(int)response.StatusCode}. {body}");
        var error = JsonSerializer.Deserialize<JsonElement>(body).GetProperty("error");
        Assert.Equal(code, error.GetProperty("code").GetString());
        return error;
    }
}
