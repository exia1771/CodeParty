using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>messages.send attachments (docs/contracts/acp-participation.md §16). Only generated fake bytes are used.</summary>
public sealed class MessageAttachmentTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;

    public MessageAttachmentTests(ServerTestFixture fixture)
    {
        this.fixture = fixture;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Receiver_download_returns_original_bytes_content_type_and_length(bool image)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var bytes = image ? TinyPng(2, 2) : Encoding.UTF8.GetBytes("Fixed receiver attachment contents");
        var sent = await fixture.SendCommandAsync<SendMessageResult>(world.Lead.Client, world.Project.ProjectId,
            CommandOperations.MessagesSend, Attachment(new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(bytes),
                Name = image ? "generated.png" : "generated.txt", MediaType = image ? "image/png" : "text/plain" }));
        var message = await fixture.GetService<IQueryService>().GetMessageAsync(world.Project.ProjectId, sent.Data.MessageId);
        var attachment = Assert.Single(message.Attachments);
        using var response = await world.Developer.Client.GetAsync(DownloadUrl(world.Project.ProjectId, message.MessageId, attachment.AttachmentId));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(attachment.MediaType, response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(bytes.Length, response.Content.Headers.ContentLength);
        Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
        Assert.True(fixture.GetService<IMetaQuery>().GetMeta().Entries.ReceiverMessageAttachments);
        using var meta = await fixture.GetJsonAsync(world.Lead.Client, "/api/v1/meta");
        Assert.True(meta.RootElement.GetProperty("data").GetProperty("entries").GetProperty("receiver_message_attachments").GetBoolean());
    }

    [Fact]
    public async Task Receiver_download_requires_the_attachment_id_to_belong_to_the_visible_message()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var bytes = TinyPng(1, 1);
        async Task<MessageView> SendAsync()
        {
            var sent = await fixture.SendCommandAsync<SendMessageResult>(world.Lead.Client, world.Project.ProjectId,
                CommandOperations.MessagesSend, Attachment(new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(bytes) }));
            return await fixture.GetService<IQueryService>().GetMessageAsync(world.Project.ProjectId, sent.Data.MessageId);
        }
        var first = await SendAsync();
        var second = await SendAsync();
        var original = Assert.Single(first.Attachments);
        var other = Assert.Single(second.Attachments);
        Assert.Equal(original.StorageRef, other.StorageRef); // Same bytes still do not grant another attachment's ID.
        foreach (var url in new[] {
            DownloadUrl(world.Project.ProjectId, first.MessageId, other.AttachmentId),
            DownloadUrl(world.Project.ProjectId, first.MessageId, Guid.NewGuid()) + "?storage_ref=" + original.StorageRef,
            DownloadUrl(world.Project.ProjectId, Guid.NewGuid(), original.AttachmentId) })
        {
            using var response = await world.Developer.Client.GetAsync(url);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task Receiver_download_keeps_message_membership_and_project_allowlist_checks()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var sent = await fixture.SendCommandAsync<SendMessageResult>(world.Lead.Client, world.Project.ProjectId,
            CommandOperations.MessagesSend, Attachment(new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(TinyPng(1, 1)) }));
        var message = await fixture.GetService<IQueryService>().GetMessageAsync(world.Project.ProjectId, sent.Data.MessageId);
        var attachment = Assert.Single(message.Attachments);
        var admin = fixture.GetService<IAdminService>();
        var outsider = (await admin.CreateAgentAsync(world.Team.TeamId,
            new CreateAgentCommand { Name = "Fixed attachment outsider", Role = "developer", Responsibilities = "Fixed test role" }, fixture.Options())).Data;
        foreach (var (agentId, projects) in new[] {
            (outsider.AgentId, new[] { world.Project.ProjectId }), // Allowed project but not a member.
            (world.Developer.Agent.AgentId, Array.Empty<Guid>()) }) // A member whose connector cannot read the project.
        {
            var connector = (await admin.CreateConnectorAsync(agentId,
                new CreateConnectorCommand { EntryType = "http", ProjectAllowlist = projects }, fixture.Options())).Data;
            var token = (await admin.IssueAccessTokenAsync(connector.ConnectorId, new IssueAccessTokenCommand(), fixture.Options())).Data;
            using var client = fixture.CreateClient(token.Token!);
            using var lookup = await client.GetAsync($"/api/v1/projects/{world.Project.ProjectId}/messages/{message.MessageId}");
            using var download = await client.GetAsync(DownloadUrl(world.Project.ProjectId, message.MessageId, attachment.AttachmentId));
            Assert.Equal(HttpStatusCode.NotFound, lookup.StatusCode);
            Assert.Equal(lookup.StatusCode, download.StatusCode);
        }
        using var anonymous = await fixture.Client.GetAsync(DownloadUrl(world.Project.ProjectId, message.MessageId, attachment.AttachmentId));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task Receiver_download_rejects_missing_or_oversized_stored_content()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var sent = await fixture.SendCommandAsync<SendMessageResult>(world.Lead.Client, world.Project.ProjectId,
            CommandOperations.MessagesSend, Attachment(new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(TinyPng(3, 2)) }));
        var message = await fixture.GetService<IQueryService>().GetMessageAsync(world.Project.ProjectId, sent.Data.MessageId);
        var attachment = Assert.Single(message.Attachments);
        var file = Path.Combine(fixture.DataDirectory, attachment.StorageRef);
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Write)) stream.SetLength(BusinessLimits.MaxAttachmentBytes + 1L);
        using (var oversized = await world.Developer.Client.GetAsync(DownloadUrl(world.Project.ProjectId, message.MessageId, attachment.AttachmentId)))
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);
        File.Delete(file);
        using var missing = await world.Developer.Client.GetAsync(DownloadUrl(world.Project.ProjectId, message.MessageId, attachment.AttachmentId));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    private static string DownloadUrl(Guid projectId, Guid messageId, Guid attachmentId) =>
        $"/api/v1/projects/{projectId}/messages/{messageId}/attachments/{attachmentId}";

    [Fact]
    public async Task Receiver_download_cannot_read_an_attachment_from_a_deleted_message_branch()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var projectId = world.Project.ProjectId;
        var sent = await fixture.SendCommandAsync<SendMessageResult>(world.Lead.Client, projectId,
            CommandOperations.MessagesSend, Attachment(new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(TinyPng(4, 2)) }));
        var queries = fixture.GetService<IQueryService>();
        var attachment = Assert.Single((await queries.GetMessageAsync(projectId, sent.Data.MessageId)).Attachments);
        var before = await queries.GetConversationBranchesAsync(projectId);
        var admin = fixture.GetService<IAdminService>();
        var next = (await admin.CreateConversationBranchAsync(projectId,
            new CreateConversationBranchCommand { ExpectedActiveBranchId = before.ActiveBranchId,
                ExpectedBranchRevision = before.BranchRevision }, fixture.Options())).Data;
        var old = next.Branches.Single(branch => branch.BranchId == before.ActiveBranchId);
        await admin.DeleteConversationBranchAsync(projectId, old.BranchId,
            new DeleteConversationBranchCommand { ExpectedActiveBranchId = next.ActiveBranchId,
                ExpectedBranchRevision = next.BranchRevision, ExpectedVersion = old.Version }, fixture.Options());
        Assert.True(File.Exists(Path.Combine(fixture.DataDirectory, attachment.StorageRef)));
        using var response = await world.Developer.Client.GetAsync(DownloadUrl(projectId, sent.Data.MessageId, attachment.AttachmentId));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Direct_chat_accepts_a_generated_multimegabyte_png_without_a_folder_and_replays_it()
    {
        var world = await fixture.CreateWorldAsync();
        var direct = (await fixture.GetService<IAdminService>().OpenDirectConversationAsync(
            world.Lead.Agent.AgentId,
            new OpenDirectConversationCommand { ConnectorId = world.Lead.Connector.ConnectorId },
            fixture.Options())).Data;
        Assert.Null(direct.Repository);
        var member = Assert.Single((await fixture.GetService<IQueryService>().GetMembersAsync(direct.ProjectId)).Members);
        var png = TinyPng(1024, 900, noise: true);
        Assert.True(png.Length > 2_500_000);
        var key = Guid.NewGuid().ToString("N");
        var command = new SendMessageCommand
        {
            Body = "",
            ClientMessageId = key,
            MembershipId = member.MembershipId,
            Attachments = [new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(png), Name = "generated.png" }]
        };

        var first = await fixture.SendCommandAsync<SendMessageResult>(world.Lead.Client, direct.ProjectId,
            CommandOperations.MessagesSend, command, key);
        var replay = await fixture.SendCommandAsync<SendMessageResult>(world.Lead.Client, direct.ProjectId,
            CommandOperations.MessagesSend, command, key);
        Assert.Equal(first.Data.MessageId, replay.Data.MessageId);
        using var lookup = await fixture.GetJsonAsync(world.Lead.Client,
            $"/api/v1/projects/{direct.ProjectId}/messages/{first.Data.MessageId}");
        var attachment = lookup.RootElement.GetProperty("data").GetProperty("attachments")[0];
        Assert.Equal(png.Length, attachment.GetProperty("byte_size").GetInt32());
        var stored = Path.Combine(fixture.DataDirectory, attachment.GetProperty("storage_ref").GetString()!);
        Assert.Equal(png, await File.ReadAllBytesAsync(stored));
    }

    [Fact]
    public async Task Inline_png_is_stored_content_addressed_and_shown_on_the_message()
    {
        var world = await fixture.CreateWorldAsync();
        var png = TinyPng(2, 2);
        var sha = Convert.ToHexStringLower(SHA256.HashData(png));

        var sent = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "look at this",
                ClientMessageId = "att-" + Guid.NewGuid().ToString("N"),
                Attachments = [new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(png), Kind = "file", Name = "shot.png" }]
            });

        var message = await fixture.GetService<IQueryService>().GetMessageAsync(world.Project.ProjectId, sent.Data.MessageId);
        var attachment = Assert.Single(message.Attachments);
        Assert.Equal("image", attachment.Kind);
        Assert.Equal("image/png", attachment.MediaType);
        Assert.Equal("shot.png", attachment.Name);
        Assert.Equal(png.Length, attachment.ByteSize);
        Assert.Equal(2, attachment.Width);
        Assert.Equal(2, attachment.Height);
        Assert.Equal($"attachments/{sha}.png", attachment.StorageRef);
        Assert.NotEqual(Guid.Empty, attachment.AttachmentId);

        var stored = Path.Combine(fixture.DataDirectory, "attachments", $"{sha}.png");
        Assert.True(File.Exists(stored));
        Assert.Equal(png, await File.ReadAllBytesAsync(stored));

        // The HTTP lookup and the page carry the same metadata; a plain message has an empty array.
        var plain = await SendPlainAsync(world, "no picture");
        using var lookup = await fixture.GetJsonAsync(
            world.Lead.Client,
            $"/api/v1/projects/{world.Project.ProjectId}/messages/{sent.Data.MessageId}");
        var lookupAttachments = lookup.RootElement.GetProperty("data").GetProperty("attachments");
        Assert.Equal(1, lookupAttachments.GetArrayLength());
        Assert.Equal($"attachments/{sha}.png", lookupAttachments[0].GetProperty("storage_ref").GetString());

        using var page = await fixture.GetJsonAsync(world.Lead.Client, $"/api/v1/projects/{world.Project.ProjectId}/messages");
        var items = page.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().ToList();
        var pageWithImage = items.Single(item => item.GetProperty("message_id").GetGuid() == sent.Data.MessageId);
        var pagePlain = items.Single(item => item.GetProperty("message_id").GetGuid() == plain.MessageId);
        Assert.Equal(1, pageWithImage.GetProperty("attachments").GetArrayLength());
        Assert.Equal("image/png", pageWithImage.GetProperty("attachments")[0].GetProperty("media_type").GetString());
        Assert.Equal(0, pagePlain.GetProperty("attachments").GetArrayLength());

        using var snapshot = await fixture.GetJsonAsync(world.Lead.Client, $"/api/v1/projects/{world.Project.ProjectId}/snapshot");
        var recent = snapshot.RootElement.GetProperty("data").GetProperty("recent_messages").EnumerateArray()
            .Single(item => item.GetProperty("message_id").GetGuid() == sent.Data.MessageId);
        Assert.Equal(1, recent.GetProperty("attachments").GetArrayLength());
    }

    [Fact]
    public async Task Path_attachments_are_read_from_the_group_folder()
    {
        var (_, project, client, folder) = await CreateGroupWithFolderAsync();
        var png = TinyPng(3, 1);
        Directory.CreateDirectory(Path.Combine(folder, "shots"));
        var file = Path.Combine(folder, "shots", "pic.png");
        await File.WriteAllBytesAsync(file, png);

        var paths = new List<string> { Path.Combine("shots", "pic.png"), "shots/pic.png", file };
        if (file.Length > 2 && char.IsAsciiLetter(file[0]) && file[1] == ':')
        {
            paths.Add($"/mnt/{char.ToLowerInvariant(file[0])}/{file[3..].Replace('\\', '/')}");
        }

        foreach (var path in paths)
        {
            var sent = await fixture.SendCommandAsync<SendMessageResult>(
                client,
                project.ProjectId,
                CommandOperations.MessagesSend,
                new SendMessageCommand
                {
                    Body = string.Empty,
                    ClientMessageId = "path-" + Guid.NewGuid().ToString("N"),
                    Attachments = [new MessageAttachmentInput { Path = path }]
                });

            var message = await fixture.GetService<IQueryService>().GetMessageAsync(project.ProjectId, sent.Data.MessageId);
            var attachment = Assert.Single(message.Attachments);
            Assert.Equal("image", attachment.Kind);
            Assert.Equal("pic.png", attachment.Name);
            Assert.Equal(3, attachment.Width);
            Assert.Equal(1, attachment.Height);
            Assert.Equal(png.Length, attachment.ByteSize);
            Assert.True(File.Exists(Path.Combine(fixture.DataDirectory, attachment.StorageRef.Replace('/', Path.DirectorySeparatorChar))));
        }

        // A non-image file keeps its hint and its extension.
        await File.WriteAllTextAsync(Path.Combine(folder, "notes.txt"), "fixed fake notes");
        var text = await fixture.SendCommandAsync<SendMessageResult>(
            client,
            project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "notes attached",
                ClientMessageId = "txt-" + Guid.NewGuid().ToString("N"),
                Attachments = [new MessageAttachmentInput { Path = "notes.txt", MediaType = "text/plain" }]
            });
        var textView = Assert.Single((await fixture.GetService<IQueryService>().GetMessageAsync(project.ProjectId, text.Data.MessageId)).Attachments);
        Assert.Equal("file", textView.Kind);
        Assert.Equal("text/plain", textView.MediaType);
        Assert.Equal("notes.txt", textView.Name);
        Assert.EndsWith(".txt", textView.StorageRef, StringComparison.Ordinal);
        Assert.Null(textView.Width);
    }

    [Fact]
    public async Task Private_harness_state_is_never_uploaded_as_a_path_attachment()
    {
        var (_, project, client, folder) = await CreateGroupWithFolderAsync();
        var state = Path.Combine(folder, "nested", ".harness", "fixed-receiver", "session.json");
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        await File.WriteAllTextAsync(state, "fixed fake session metadata");
        using var response = await PostAsync(client, project.ProjectId,
            Attachment(new MessageAttachmentInput { Path = state }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ReadErrorCode(response));
        Assert.Empty((await fixture.GetService<IQueryService>().GetMessagesAsync(project.ProjectId, null, null)).Items);
    }

    [Fact]
    public async Task Paths_outside_the_folder_missing_files_and_groups_without_a_folder_are_rejected()
    {
        var (world, project, client, folder) = await CreateGroupWithFolderAsync();
        var outside = Path.Combine(Path.GetDirectoryName(folder)!, $"outside-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(outside, TinyPng(1, 1));

        var escape = await PostAsync(client, project.ProjectId, Attachment(new MessageAttachmentInput { Path = ".." + Path.DirectorySeparatorChar + Path.GetFileName(outside) }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, escape.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ReadErrorCode(escape));

        var absoluteEscape = await PostAsync(client, project.ProjectId, Attachment(new MessageAttachmentInput { Path = outside }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, absoluteEscape.StatusCode);

        var missing = await PostAsync(client, project.ProjectId, Attachment(new MessageAttachmentInput { Path = "nothing-here.png" }));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("NOT_FOUND", await ReadErrorCode(missing));

        // A directory is not a file either.
        Directory.CreateDirectory(Path.Combine(folder, "dir"));
        var directory = await PostAsync(client, project.ProjectId, Attachment(new MessageAttachmentInput { Path = "dir" }));
        Assert.Equal(HttpStatusCode.NotFound, directory.StatusCode);

        var noFolder = await PostAsync(world.Lead.Client, world.Project.ProjectId, Attachment(new MessageAttachmentInput { Path = "pic.png" }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noFolder.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ReadErrorCode(noFolder));

        // Error responses never echo the path or name.
        Assert.DoesNotContain("nothing-here", await missing.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain("outside-", await escape.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replaying_with_the_same_attachments_is_idempotent_and_a_different_attachment_conflicts()
    {
        var world = await fixture.CreateWorldAsync();
        var png = TinyPng(2, 2);
        var sha = Convert.ToHexStringLower(SHA256.HashData(png));
        var key = Guid.NewGuid().ToString("N");
        var clientMessageId = "replay-" + Guid.NewGuid().ToString("N");
        SendMessageCommand Command(byte[] bytes) => new()
        {
            Body = "same",
            ClientMessageId = clientMessageId,
            Attachments = [new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(bytes) }]
        };

        var first = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client, world.Project.ProjectId, CommandOperations.MessagesSend, Command(png), key);
        var again = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client, world.Project.ProjectId, CommandOperations.MessagesSend, Command(png), key);
        // The second idempotency layer: a new key but the same client_message_id and content.
        var newKey = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client, world.Project.ProjectId, CommandOperations.MessagesSend, Command(png), Guid.NewGuid().ToString("N"));

        Assert.Equal(first.Data.MessageId, again.Data.MessageId);
        Assert.Equal(first.Data.MessageId, newKey.Data.MessageId);

        await using (var session = await fixture.GetService<IDataSessionFactory>().BeginReadAsync(CancellationToken.None))
        {
            Assert.Equal(1, session.QueryNoTracking<MessageAttachment>().Count(a => a.MessageId == first.Data.MessageId));
        }

        Assert.Single(Directory.GetFiles(Path.Combine(fixture.DataDirectory, "attachments"), $"{sha}.*"));

        var different = await PostAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            Command(TinyPng(1, 1)),
            Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
        Assert.Equal("IDEMPOTENCY_CONFLICT", await ReadErrorCode(different));

        var dropped = await PostAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            new SendMessageCommand { Body = "same", ClientMessageId = clientMessageId },
            Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.Conflict, dropped.StatusCode);
    }

    [Fact]
    public async Task Body_may_be_empty_only_when_an_attachment_is_present()
    {
        var world = await fixture.CreateWorldAsync();

        var withImage = await PostAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            new SendMessageCommand
            {
                Body = string.Empty,
                ClientMessageId = "empty-" + Guid.NewGuid().ToString("N"),
                Attachments = [new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(TinyPng(1, 1)) }]
            });
        Assert.Equal(HttpStatusCode.OK, withImage.StatusCode);

        var without = await PostAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            new SendMessageCommand { Body = string.Empty, ClientMessageId = "empty-" + Guid.NewGuid().ToString("N") });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, without.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ReadErrorCode(without));

        var emptyList = await PostAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            new SendMessageCommand { Body = string.Empty, ClientMessageId = "empty-" + Guid.NewGuid().ToString("N"), Attachments = [] });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, emptyList.StatusCode);
    }

    [Fact]
    public async Task Attachment_count_size_and_shape_limits_are_enforced()
    {
        var world = await fixture.CreateWorldAsync();
        var png = Convert.ToBase64String(TinyPng(1, 1));

        var tooMany = await PostAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            Attachment(Enumerable.Range(0, BusinessLimits.MaxAttachmentsPerMessage + 1)
                .Select(_ => new MessageAttachmentInput { DataBase64 = png })
                .ToArray()));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooMany.StatusCode);
        Assert.Equal("VALIDATION_ERROR", await ReadErrorCode(tooMany));

        var oversized = new byte[BusinessLimits.MaxInlineAttachmentBytes + 1];
        oversized[0] = 0x42;
        var tooBig = await PostAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            Attachment(new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(oversized) }));
        Assert.Equal((HttpStatusCode)413, tooBig.StatusCode);
        Assert.Equal("PAYLOAD_TOO_LARGE", await ReadErrorCode(tooBig));

        var both = await PostAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            Attachment(new MessageAttachmentInput { DataBase64 = png, Path = "a.png" }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, both.StatusCode);

        var neither = await PostAsync(world.Lead.Client, world.Project.ProjectId, Attachment(new MessageAttachmentInput { Name = "x" }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, neither.StatusCode);

        var badBase64 = await PostAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            Attachment(new MessageAttachmentInput { DataBase64 = "not*base64!" }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badBase64.StatusCode);

        var notAnImage = await PostAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            Attachment(new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("fixed fake text")), Kind = "image" }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, notAnImage.StatusCode);

        var longName = await PostAsync(
            world.Lead.Client,
            world.Project.ProjectId,
            Attachment(new MessageAttachmentInput { DataBase64 = png, Name = new string('n', BusinessLimits.MaxAttachmentNameLength + 1) }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, longName.StatusCode);
    }

    [Fact]
    public async Task Twelve_mixed_attachments_are_accepted_readable_and_keep_their_order()
    {
        var world = await fixture.CreateWorldAsync();
        var pngBytes = TinyPng(1, 1);
        var textBytes = Encoding.UTF8.GetBytes("fixed synthetic file contents");
        var inputs = Enumerable.Range(0, BusinessLimits.MaxAttachmentsPerMessage)
            .Select(index =>
            {
                var image = index % 2 == 0;
                return new MessageAttachmentInput
                {
                    DataBase64 = Convert.ToBase64String(image ? pngBytes : textBytes),
                    Name = $"fixed-{index:00}.{(image ? "png" : "txt")}",
                    Kind = image ? "image" : "file"
                };
            })
            .ToArray();

        var sent = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            Attachment(inputs));

        var message = await fixture.GetService<IQueryService>().GetMessageAsync(world.Project.ProjectId, sent.Data.MessageId);
        Assert.Equal(BusinessLimits.MaxAttachmentsPerMessage, message.Attachments.Count);
        Assert.Equal(inputs.Select(input => input.Name), message.Attachments.Select(attachment => attachment.Name));
        for (var index = 0; index < inputs.Length; index++)
        {
            var attachment = message.Attachments[index];
            Assert.Equal(index % 2 == 0 ? "image" : "file", attachment.Kind);
            using var response = await world.Developer.Client.GetAsync(
                DownloadUrl(world.Project.ProjectId, message.MessageId, attachment.AttachmentId));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(index % 2 == 0 ? pngBytes : textBytes, await response.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public async Task Inline_files_get_a_clean_name_sanitised_hint_and_extension()
    {
        var world = await fixture.CreateWorldAsync();
        var bytes = Encoding.UTF8.GetBytes("fixed fake report");

        var sent = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand
            {
                Body = "report",
                ClientMessageId = "file-" + Guid.NewGuid().ToString("N"),
                Attachments =
                [
                    new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(bytes), Name = "..\\sub\\re\tport.LOG", MediaType = "Text/Plain" },
                    new MessageAttachmentInput { DataBase64 = Convert.ToBase64String(bytes), MediaType = "not a media type" }
                ]
            });

        var message = await fixture.GetService<IQueryService>().GetMessageAsync(world.Project.ProjectId, sent.Data.MessageId);
        Assert.Equal(2, message.Attachments.Count);
        Assert.Equal("report.LOG", message.Attachments[0].Name);
        Assert.Equal("text/plain", message.Attachments[0].MediaType);
        Assert.Equal("file", message.Attachments[0].Kind);
        Assert.EndsWith(".log", message.Attachments[0].StorageRef, StringComparison.Ordinal);
        Assert.Equal("attachment.bin", message.Attachments[1].Name);
        Assert.Equal("application/octet-stream", message.Attachments[1].MediaType);
        Assert.EndsWith(".bin", message.Attachments[1].StorageRef, StringComparison.Ordinal);
    }

    private async Task<(World World, ProjectView Project, HttpClient Client, string Folder)> CreateGroupWithFolderAsync()
    {
        var world = await fixture.CreateWorldAsync();
        var folder = Path.Combine(fixture.DataDirectory, "groups", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var project = await fixture.GetService<IAdminService>().CreateProjectAsync(
            world.Team.TeamId,
            new CreateProjectCommand
            {
                Name = "Folder group",
                Repository = folder,
                DefaultBranch = "main",
                MemberAgentIds = [world.Lead.Agent.AgentId]
            },
            fixture.Options());
        var member = await fixture.ConnectAsync(world.Lead.Agent, project.Data.ProjectId);
        return (world, project.Data, member.Client, folder);
    }

    private async Task<SendMessageResult> SendPlainAsync(World world, string body)
    {
        var result = await fixture.SendCommandAsync<SendMessageResult>(
            world.Lead.Client,
            world.Project.ProjectId,
            CommandOperations.MessagesSend,
            new SendMessageCommand { Body = body, ClientMessageId = "plain-" + Guid.NewGuid().ToString("N") });
        return result.Data;
    }

    private Task<HttpResponseMessage> PostAsync(HttpClient client, Guid projectId, SendMessageCommand command, string? idempotencyKey = null) =>
        fixture.PostCommandRawAsync(
            client,
            projectId,
            CommandOperations.MessagesSend,
            JsonSerializer.SerializeToElement(command, HarnessJson.Options),
            idempotencyKey);

    private static SendMessageCommand Attachment(params MessageAttachmentInput[] attachments) => new()
    {
        Body = "with attachment",
        ClientMessageId = "a-" + Guid.NewGuid().ToString("N"),
        Attachments = attachments
    };

    private static async Task<string> ReadErrorCode(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("error").GetProperty("code").GetString() ?? string.Empty;
    }

    /// <summary>A valid opaque RGB PNG of the given size, built here so no real picture is needed.</summary>
    internal static byte[] TinyPng(int width, int height, bool noise = false)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var ihdr = new byte[13];
        WriteBig32(ihdr, 0, width);
        WriteBig32(ihdr, 4, height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WriteChunk(output, "IHDR", ihdr);

        var raw = new byte[height * (1 + width * 3)];
        for (var row = 0; row < height; row++)
        {
            var offset = row * (1 + width * 3) + 1;
            for (var column = 0; column < width; column++)
            {
                raw[offset + column * 3] = 0x33;
                raw[offset + column * 3 + 1] = 0x99;
                raw[offset + column * 3 + 2] = 0xCC;
            }
        }

        if (noise)
        {
            new Random(17).NextBytes(raw);
            for (var row = 0; row < height; row++)
            {
                raw[row * (1 + width * 3)] = 0;
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        var length = new byte[4];
        WriteBig32(length, 0, data.Length);
        output.Write(length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);
        var crc = new byte[4];
        WriteBig32(crc, 0, (int)Crc32(typeBytes.Concat(data).ToArray()));
        output.Write(crc);
    }

    private static void WriteBig32(byte[] target, int offset, int value)
    {
        target[offset] = (byte)(value >> 24);
        target[offset + 1] = (byte)(value >> 16);
        target[offset + 2] = (byte)(value >> 8);
        target[offset + 3] = (byte)value;
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return crc ^ 0xFFFFFFFFu;
    }
}
