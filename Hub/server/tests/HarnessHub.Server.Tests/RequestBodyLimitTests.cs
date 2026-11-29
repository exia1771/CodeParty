using System.Net;
using System.Text.Json;
using HarnessHub.Domain;
using HarnessHub.Transports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace HarnessHub.Server.Tests;

/// <summary>Real Kestrel regressions: TestServer does not enforce MaxRequestBodySize.</summary>
public sealed class RequestBodyLimitTests : IClassFixture<ServerTestFixture>
{
    private readonly ServerTestFixture fixture;
    public RequestBodyLimitTests(ServerTestFixture fixture) => this.fixture = fixture;

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Oversized_requests_return_413_with_or_without_content_length(bool mcp, bool knownLength)
    {
        var world = await fixture.CreateWorldAsync();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        // The fixture owns an isolated temporary database and token; this server only reads it.
        builder.Services.AddHarnessHubServer(options => options.AppDataDirectory = fixture.DataDirectory);
        await using var app = builder.Build();
        app.MapHarnessHubEndpoints();
        await app.StartAsync();
        // Cold-start SQLite/Kestrel initialization under full-suite load can exceed SocketsHttpHandler's
        // 1-second Expect100ContinueTimeout, causing HttpClient to stream the 64 MiB body before Kestrel
        // returns 413 and closes the unread connection with TCP reset.
        using var client = new HttpClient(new SocketsHttpHandler
        {
            Expect100ContinueTimeout = TimeSpan.FromSeconds(30)
        })
        {
            BaseAddress = new Uri(Assert.Single(app.Urls))
        };
        client.DefaultRequestHeaders.Authorization = new("Bearer", world.Lead.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            mcp ? "/mcp" : $"/api/v1/projects/{world.Project.ProjectId}/commands")
        {
            Content = new OversizedJsonContent(knownLength)
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        request.Headers.ExpectContinue = true;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("PAYLOAD_TOO_LARGE", body.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.True(response.Headers.Contains("X-Request-Id"));
        await app.StopAsync();
    }

    private sealed class OversizedJsonContent : HttpContent
    {
        private readonly bool knownLength;
        private const string Prefix = "{\"payload\":{\"padding\":\"";
        private const string Suffix = "\"}}";
        private const long Size = BusinessLimits.CommandBodyBytes + 1L;
        public OversizedJsonContent(bool knownLength)
        {
            this.knownLength = knownLength;
            Headers.ContentType = new("application/json");
        }
        protected override bool TryComputeLength(out long length)
        {
            length = Size;
            return knownLength;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(Prefix));
            var spaces = new byte[64 * 1024];
            Array.Fill(spaces, (byte)' ');
            for (long remaining = Size - Prefix.Length - Suffix.Length; remaining > 0;)
            {
                var count = (int)Math.Min(spaces.Length, remaining);
                await stream.WriteAsync(spaces.AsMemory(0, count));
                remaining -= count;
            }
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(Suffix));
        }
    }
}
