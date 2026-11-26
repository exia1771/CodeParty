using System.Net;
using System.Text;
using System.Text.Json;
using HarnessHub.Application;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Queries;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Attachment reads use the real authenticated MCP transport and isolated SQLite store.</summary>
public sealed class McpAttachmentTests(ServerTestFixture fixture) : IClassFixture<ServerTestFixture>
{
    [Fact]
    public async Task Default_message_read_stays_metadata_only_and_single_attachment_metadata_needs_no_file()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var bytes = Encoding.UTF8.GetBytes("Fixed metadata-only attachment bytes");
        var message = await SendAsync(world, File(bytes, "metadata.txt"));
        var attachment = Assert.Single(message.Attachments);
        // Metadata must not depend on downloading or opening content.
        System.IO.File.Delete(Path.Combine(fixture.DataDirectory, attachment.StorageRef));
        await using var client = await CreateClientAsync(world.Lead);

        var result = await client.CallToolAsync("messages_get", MessageArguments(world, message));
        Assert.NotEqual(true, result.IsError);
        Assert.Single(result.Content);
        using var json = Json(result);
        Assert.Equal(message.MessageId, json.RootElement.GetProperty("message_id").GetGuid());
        Assert.Equal(attachment.AttachmentId,
            Assert.Single(json.RootElement.GetProperty("attachments").EnumerateArray()).GetProperty("attachment_id").GetGuid());
        Assert.False(json.RootElement.TryGetProperty("attachment_results", out _));
        Assert.DoesNotContain(Convert.ToBase64String(bytes), Assert.IsType<TextContentBlock>(result.Content[0]).Text);

        var single = await client.CallToolAsync("attachments_get", AttachmentArguments(world, message, attachment));
        Assert.NotEqual(true, single.IsError);
        Assert.Single(single.Content);
        using var metadata = Json(single);
        Assert.Equal("metadata", metadata.RootElement.GetProperty("attachment_output").GetString());
        Assert.Equal(0, metadata.RootElement.GetProperty("returned_bytes").GetInt64());
        var item = Assert.Single(metadata.RootElement.GetProperty("attachment_results").EnumerateArray());
        Assert.Equal(attachment.AttachmentId, item.GetProperty("attachment_id").GetGuid());
        Assert.False(item.TryGetProperty("data_base64", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Base64_returns_original_bytes_and_keeps_the_HTTP_download_compatible(bool image)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var bytes = image ? MessageAttachmentTests.TinyPng(7, 3) : Encoding.UTF8.GetBytes("Fixed MCP file contents");
        var message = await SendAsync(world, File(bytes, image ? "screenshot.png" : "notes.txt"));
        var attachment = Assert.Single(message.Attachments);
        await using var client = await CreateClientAsync(world.Developer);

        var arguments = AttachmentArguments(world, message, attachment);
        arguments["output"] = "base64";
        var result = await client.CallToolAsync("attachments_get", arguments);
        Assert.NotEqual(true, result.IsError);
        Assert.Single(result.Content);
        using var json = Json(result);
        var item = Assert.Single(json.RootElement.GetProperty("attachment_results").EnumerateArray());
        Assert.Equal(attachment.AttachmentId, item.GetProperty("attachment_id").GetGuid());
        Assert.Equal("returned", item.GetProperty("status").GetString());
        Assert.Equal(bytes, Convert.FromBase64String(item.GetProperty("data_base64").GetString()!));
        Assert.Equal(bytes.Length, json.RootElement.GetProperty("returned_bytes").GetInt64());

        using var download = await world.Developer.Client.GetAsync(DownloadUrl(world, message, attachment));
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(attachment.MediaType, download.Content.Headers.ContentType!.MediaType);
        Assert.Equal(bytes.Length, download.Content.Headers.ContentLength);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Image_blocks_match_explicit_attachment_order_and_selection()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var firstBytes = MessageAttachmentTests.TinyPng(2, 4);
        var secondBytes = MessageAttachmentTests.TinyPng(6, 3);
        var message = await SendAsync(world, File(firstBytes, "first.png"), File(secondBytes, "second.png"));
        await using var client = await CreateClientAsync(world.Lead);
        var arguments = MessageArguments(world, message);
        arguments["attachment_output"] = "image";
        arguments["attachment_ids"] = message.Attachments.Reverse().Select(item => item.AttachmentId).ToArray();
        var result = await client.CallToolAsync("messages_get", arguments);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal(3, result.Content.Count);
        using var json = Json(result);
        var items = json.RootElement.GetProperty("attachment_results").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        for (var index = 0; index < items.Length; index++)
        {
            var expected = message.Attachments[1 - index];
            Assert.Equal(expected.AttachmentId, items[index].GetProperty("attachment_id").GetGuid());
            var contentIndex = items[index].GetProperty("content_index").GetInt32();
            Assert.Equal(index + 1, contentIndex);
            var block = Assert.IsType<ImageContentBlock>(result.Content[contentIndex]);
            Assert.Equal("image/png", block.MimeType);
            Assert.Equal(index == 0 ? secondBytes : firstBytes, block.DecodedData.ToArray());
        }
        Assert.Equal(firstBytes.Length + secondBytes.Length, json.RootElement.GetProperty("returned_bytes").GetInt64());

        arguments["attachment_ids"] = new[] { message.Attachments[0].AttachmentId };
        var selected = await client.CallToolAsync("messages_get", arguments);
        Assert.NotEqual(true, selected.IsError);
        Assert.Equal(2, selected.Content.Count);
        using var selectedJson = Json(selected);
        Assert.Equal(message.Attachments[0].AttachmentId,
            Assert.Single(selectedJson.RootElement.GetProperty("attachment_results").EnumerateArray()).GetProperty("attachment_id").GetGuid());
        Assert.Equal(firstBytes, Assert.IsType<ImageContentBlock>(selected.Content[1]).DecodedData.ToArray());
    }

    [Fact]
    public async Task Total_budget_failure_preserves_prior_complete_content_and_per_item_results()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var firstBytes = MessageAttachmentTests.TinyPng(4, 7);
        var secondBytes = MessageAttachmentTests.TinyPng(8, 2);
        var message = await SendAsync(world, File(firstBytes, "budget-first.png"), File(secondBytes, "budget-second.png"));
        await using var client = await CreateClientAsync(world.Lead);
        var arguments = MessageArguments(world, message);
        arguments["attachment_output"] = "image";
        arguments["max_total_bytes"] = firstBytes.Length + secondBytes.Length - 1;
        var result = await client.CallToolAsync("messages_get", arguments);

        Assert.Equal(true, result.IsError);
        Assert.Equal(2, result.Content.Count);
        using var json = Json(result);
        var items = json.RootElement.GetProperty("attachment_results").EnumerateArray().ToArray();
        Assert.Equal("returned", items[0].GetProperty("status").GetString());
        Assert.Equal("error", items[1].GetProperty("status").GetString());
        Assert.Equal("total_budget_exceeded", items[1].GetProperty("reason").GetString());
        Assert.Equal(message.Attachments[1].AttachmentId, items[1].GetProperty("attachment_id").GetGuid());
        Assert.Equal(firstBytes.Length, json.RootElement.GetProperty("returned_bytes").GetInt64());
        Assert.Equal(firstBytes, Assert.IsType<ImageContentBlock>(result.Content[1]).DecodedData.ToArray());
    }

    [Fact]
    public async Task Unsupported_local_path_nonimage_and_single_budget_are_explicit_failures()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var bytes = Encoding.UTF8.GetBytes("Fixed nonimage MCP attachment");
        var message = await SendAsync(world, File(bytes, "nonimage.txt"));
        var attachment = Assert.Single(message.Attachments);
        await using var client = await CreateClientAsync(world.Lead);
        foreach (var (mode, budget, reason) in new[]
        {
            ("path", 5 * 1024 * 1024, "local_path_requires_receiver"),
            ("image", 5 * 1024 * 1024, "not_image"),
            ("base64", bytes.Length - 1, "attachment_budget_exceeded")
        })
        {
            var arguments = AttachmentArguments(world, message, attachment);
            arguments["output"] = mode;
            arguments["max_attachment_bytes"] = budget;
            var result = await client.CallToolAsync("attachments_get", arguments);
            Assert.Equal(true, result.IsError);
            Assert.Single(result.Content);
            using var json = Json(result);
            var item = Assert.Single(json.RootElement.GetProperty("attachment_results").EnumerateArray());
            Assert.Equal("error", item.GetProperty("status").GetString());
            Assert.Equal(reason, item.GetProperty("reason").GetString());
            Assert.False(item.TryGetProperty("data_base64", out _));
            Assert.False(item.TryGetProperty("path", out _));
            Assert.Equal(0, json.RootElement.GetProperty("returned_bytes").GetInt64());
        }
    }

    [Fact]
    public async Task Attachment_ID_cannot_be_substituted_from_a_different_message_even_for_identical_bytes()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var bytes = MessageAttachmentTests.TinyPng(9, 4);
        var first = await SendAsync(world, File(bytes, "id-first.png"));
        var second = await SendAsync(world, File(bytes, "id-second.png"));
        var original = Assert.Single(first.Attachments);
        var other = Assert.Single(second.Attachments);
        Assert.Equal(original.StorageRef, other.StorageRef);
        await using var client = await CreateClientAsync(world.Lead);

        var arguments = AttachmentArguments(world, first, other);
        arguments["output"] = "base64";
        AssertBusinessError(await client.CallToolAsync("attachments_get", arguments), "NOT_FOUND");
        arguments["attachment_id"] = original.AttachmentId;
        arguments["message_id"] = Guid.NewGuid();
        AssertBusinessError(await client.CallToolAsync("attachments_get", arguments), "NOT_FOUND");
        var batch = MessageArguments(world, first);
        batch["attachment_output"] = "base64";
        batch["attachment_ids"] = new[] { original.AttachmentId, other.AttachmentId };
        AssertBusinessError(await client.CallToolAsync("messages_get", batch), "NOT_FOUND");
    }

    [Fact]
    public async Task Invalid_mode_budgets_and_duplicate_selection_are_rejected_without_content()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var message = await SendAsync(world, File(MessageAttachmentTests.TinyPng(3, 8), "validation.png"));
        var attachment = Assert.Single(message.Attachments);
        await using var client = await CreateClientAsync(world.Lead);
        foreach (var (field, value) in new (string, object)[]
        {
            ("attachment_output", "automatic"),
            ("max_attachment_bytes", 0),
            ("max_attachment_bytes", 10 * 1024 * 1024 + 1),
            ("max_total_bytes", 0),
            ("max_total_bytes", 10 * 1024 * 1024 + 1),
            ("attachment_ids", new[] { attachment.AttachmentId, attachment.AttachmentId })
        })
        {
            var arguments = MessageArguments(world, message);
            arguments["attachment_output"] = "base64";
            arguments[field] = value;
            AssertBusinessError(await client.CallToolAsync("messages_get", arguments), "VALIDATION_ERROR");
        }
    }

    [Fact]
    public async Task Attachment_reads_keep_project_allowlist_and_membership_checks()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var message = await SendAsync(world, File(MessageAttachmentTests.TinyPng(5, 5), "authorization.png"));
        var attachment = Assert.Single(message.Attachments);
        var admin = fixture.GetService<IAdminService>();
        var outsider = (await admin.CreateAgentAsync(world.Team.TeamId,
            new CreateAgentCommand { Name = "Fixed MCP attachment outsider", Role = "developer", Responsibilities = "Fixed test role" },
            fixture.Options())).Data;
        foreach (var (agentId, projects) in new[]
        {
            (outsider.AgentId, new[] { world.Project.ProjectId }),
            (world.Developer.Agent.AgentId, Array.Empty<Guid>())
        })
        {
            var connector = (await admin.CreateConnectorAsync(agentId,
                new CreateConnectorCommand { EntryType = "http", ProjectAllowlist = projects }, fixture.Options())).Data;
            var token = (await admin.IssueAccessTokenAsync(connector.ConnectorId, new IssueAccessTokenCommand(), fixture.Options())).Data;
            using var http = fixture.CreateClient(token.Token!);
            await using var client = await CreateClientAsync(http);
            var arguments = AttachmentArguments(world, message, attachment);
            arguments["output"] = "base64";
            AssertBusinessError(await client.CallToolAsync("attachments_get", arguments), "NOT_FOUND");
            var batch = MessageArguments(world, message);
            batch["attachment_output"] = "image";
            AssertBusinessError(await client.CallToolAsync("messages_get", batch), "NOT_FOUND");
        }
    }

    [Fact]
    public async Task Missing_or_changed_stored_content_is_reported_without_returning_unverified_bytes()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var bytes = Encoding.UTF8.GetBytes("Fixed missing-or-changed MCP attachment bytes");
        var message = await SendAsync(world, File(bytes, "integrity.txt"));
        var attachment = Assert.Single(message.Attachments);
        var path = Path.Combine(fixture.DataDirectory, attachment.StorageRef);
        await using var client = await CreateClientAsync(world.Lead);
        var arguments = AttachmentArguments(world, message, attachment);
        arguments["output"] = "base64";

        var changed = bytes.ToArray();
        changed[0] ^= 1;
        await System.IO.File.WriteAllBytesAsync(path, changed);
        var mismatch = await client.CallToolAsync("attachments_get", arguments);
        Assert.Equal(true, mismatch.IsError);
        Assert.Single(mismatch.Content);
        using (var json = Json(mismatch))
        {
            var item = Assert.Single(json.RootElement.GetProperty("attachment_results").EnumerateArray());
            Assert.Equal("content_mismatch", item.GetProperty("reason").GetString());
            Assert.False(item.TryGetProperty("data_base64", out _));
        }

        System.IO.File.Delete(path);
        var missing = await client.CallToolAsync("attachments_get", arguments);
        Assert.Equal(true, missing.IsError);
        Assert.Single(missing.Content);
        using var missingJson = Json(missing);
        Assert.Equal("not_found", Assert.Single(missingJson.RootElement.GetProperty("attachment_results").EnumerateArray())
            .GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Real_image_above_default_budget_requires_explicit_larger_budget_and_returns_original_bytes()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var bytes = MessageAttachmentTests.TinyPng(1536, 1280, noise: true);
        Assert.InRange(bytes.Length, 5 * 1024 * 1024 + 1, 10 * 1024 * 1024);
        var message = await SendAsync(world, File(bytes, "large-generated.png"));
        var attachment = Assert.Single(message.Attachments);
        await using var client = await CreateClientAsync(world.Developer);
        var arguments = AttachmentArguments(world, message, attachment);
        arguments["output"] = "image";

        var defaultBudget = await client.CallToolAsync("attachments_get", arguments);
        AssertItemFailure(defaultBudget, "attachment_budget_exceeded");

        arguments["max_attachment_bytes"] = 10 * 1024 * 1024;
        var enlargedBudget = await client.CallToolAsync("attachments_get", arguments);
        Assert.NotEqual(true, enlargedBudget.IsError);
        Assert.Equal(2, enlargedBudget.Content.Count);
        using var json = Json(enlargedBudget);
        var item = Assert.Single(json.RootElement.GetProperty("attachment_results").EnumerateArray());
        Assert.Equal(attachment.AttachmentId, item.GetProperty("attachment_id").GetGuid());
        Assert.Equal(1, item.GetProperty("content_index").GetInt32());
        Assert.Equal(bytes.Length, json.RootElement.GetProperty("returned_bytes").GetInt64());
        var block = Assert.IsType<ImageContentBlock>(enlargedBudget.Content[1]);
        Assert.Equal("image/png", block.MimeType);
        Assert.Equal(bytes, block.DecodedData.ToArray());
    }

    [Theory]
    [InlineData(0, "content_mismatch")]
    [InlineData(10 * 1024 * 1024 + 1, "attachment_budget_exceeded")]
    public async Task Empty_or_oversized_stored_file_returns_no_content(int storedLength, string reason)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var bytes = Encoding.UTF8.GetBytes($"Fixed stored-length attachment case {storedLength}");
        var message = await SendAsync(world, File(bytes, "stored-length.txt"));
        var attachment = Assert.Single(message.Attachments);
        var path = Path.Combine(fixture.DataDirectory, attachment.StorageRef);
        // Grow the file without allocating a huge fixture buffer. The reader must check its size
        // before allocating content or encoding a response, even when metadata still says small.
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write)) stream.SetLength(storedLength);
        await using var client = await CreateClientAsync(world.Developer);
        var arguments = AttachmentArguments(world, message, attachment);
        arguments["output"] = "base64";

        AssertItemFailure(await client.CallToolAsync("attachments_get", arguments), reason);
    }

    [Theory]
    [InlineData("image")]
    [InlineData("base64")]
    public async Task Image_MIME_metadata_must_match_original_bytes_for_every_content_output(string output)
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var message = await SendAsync(world, File(MessageAttachmentTests.TinyPng(13, 7), "mismatched-mime.png"));
        var attachment = Assert.Single(message.Attachments);
        var databasePath = fixture.GetService<HarnessHubServerOptions>().ResolveDatabasePath();
        await using (var connection = new SqliteConnection($"Data Source={databasePath};Default Timeout=5"))
        {
            await connection.OpenAsync();
            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE message_attachments SET media_type = 'image/jpeg' WHERE id = $id";
            update.Parameters.AddWithValue("$id", attachment.AttachmentId.ToString());
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }
        await using var client = await CreateClientAsync(world.Developer);
        var arguments = AttachmentArguments(world, message, attachment);
        arguments["output"] = output;

        AssertItemFailure(await client.CallToolAsync("attachments_get", arguments), "content_mismatch");
    }

    [Fact]
    public async Task Single_attachment_invalid_mode_identifies_the_output_parameter()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var message = await SendAsync(world, File(MessageAttachmentTests.TinyPng(12, 4), "invalid-output.png"));
        await using var client = await CreateClientAsync(world.Lead);
        var arguments = AttachmentArguments(world, message, Assert.Single(message.Attachments));
        arguments["output"] = "automatic";

        var result = await client.CallToolAsync("attachments_get", arguments);
        AssertBusinessError(result, "VALIDATION_ERROR");
        using var json = Json(result);
        Assert.Equal("output", json.RootElement.GetProperty("error").GetProperty("details").GetProperty("field").GetString());
    }

    [Fact]
    public async Task Revoked_connector_cannot_continue_reading_content_through_MCP_or_HTTP()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        var message = await SendAsync(world, File(MessageAttachmentTests.TinyPng(14, 3), "revoked-access.png"));
        var attachment = Assert.Single(message.Attachments);
        await using var client = await CreateClientAsync(world.Developer);
        var arguments = AttachmentArguments(world, message, attachment);
        arguments["output"] = "base64";
        var before = await client.CallToolAsync("attachments_get", arguments);
        Assert.NotEqual(true, before.IsError);

        await fixture.GetService<IAdminService>().RevokeConnectorAsync(world.Developer.Connector.ConnectorId, fixture.Options());

        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id = 1, method = "tools/call",
                @params = new { name = "attachments_get", arguments }
            }), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var mcp = await world.Developer.Client.SendAsync(request);
        using var download = await world.Developer.Client.GetAsync(DownloadUrl(world, message, attachment));
        Assert.Equal(HttpStatusCode.Unauthorized, mcp.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, download.StatusCode);
        Assert.DoesNotContain(Convert.ToBase64String(MessageAttachmentTests.TinyPng(14, 3)), await mcp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Meta_advertises_the_versioned_MCP_attachment_capability()
    {
        var world = await fixture.CreateWorldAsync(includeReviewer: false);
        using var json = await fixture.GetJsonAsync(world.Lead.Client, "/api/v1/meta");
        var data = json.RootElement.GetProperty("data");
        Assert.True(data.GetProperty("entries").GetProperty("mcp").GetBoolean());
        Assert.Contains("mcp-attachment-content/1",
            data.GetProperty("protocol_support").EnumerateArray().Select(item => item.GetString()));
    }

    private async Task<MessageView> SendAsync(World world, params MessageAttachmentInput[] attachments)
    {
        var sent = await fixture.SendCommandAsync<SendMessageResult>(world.Lead.Client, world.Project.ProjectId,
            CommandOperations.MessagesSend, new SendMessageCommand
            {
                Body = "Fixed MCP attachment test message",
                ClientMessageId = "mcp-attachment-" + Guid.NewGuid().ToString("N"),
                Attachments = attachments
            });
        return await fixture.GetService<IQueryService>().GetMessageAsync(world.Project.ProjectId, sent.Data.MessageId);
    }

    private static MessageAttachmentInput File(byte[] bytes, string name) => new()
    {
        DataBase64 = Convert.ToBase64String(bytes), Name = name, MediaType = "text/plain"
    };

    private static Dictionary<string, object?> MessageArguments(World world, MessageView message) => new()
    {
        ["project_id"] = world.Project.ProjectId, ["message_id"] = message.MessageId
    };

    private static Dictionary<string, object?> AttachmentArguments(World world, MessageView message, MessageAttachmentView attachment)
    {
        var arguments = MessageArguments(world, message);
        arguments["attachment_id"] = attachment.AttachmentId;
        return arguments;
    }

    private static string DownloadUrl(World world, MessageView message, MessageAttachmentView attachment) =>
        $"/api/v1/projects/{world.Project.ProjectId}/messages/{message.MessageId}/attachments/{attachment.AttachmentId}";

    private static Task<McpClient> CreateClientAsync(Member member) => CreateClientAsync(member.Client);

    private static Task<McpClient> CreateClientAsync(HttpClient http)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp
        }, http, NullLoggerFactory.Instance, ownsHttpClient: false);
        return McpClient.CreateAsync(transport, loggerFactory: NullLoggerFactory.Instance);
    }

    private static JsonDocument Json(CallToolResult result) =>
        JsonDocument.Parse(Assert.IsType<TextContentBlock>(result.Content[0]).Text);

    private static void AssertItemFailure(CallToolResult result, string reason)
    {
        Assert.Equal(true, result.IsError);
        Assert.Single(result.Content);
        using var json = Json(result);
        var item = Assert.Single(json.RootElement.GetProperty("attachment_results").EnumerateArray());
        Assert.Equal("error", item.GetProperty("status").GetString());
        Assert.Equal(reason, item.GetProperty("reason").GetString());
        Assert.False(item.TryGetProperty("data_base64", out _));
        Assert.False(item.TryGetProperty("content_index", out _));
        Assert.Equal(0, json.RootElement.GetProperty("returned_bytes").GetInt64());
    }

    private static void AssertBusinessError(CallToolResult result, string code)
    {
        Assert.Equal(true, result.IsError);
        Assert.Single(result.Content);
        using var json = Json(result);
        Assert.Equal(code, json.RootElement.GetProperty("error").GetProperty("business_code").GetString());
    }
}
