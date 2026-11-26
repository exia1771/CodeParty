using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;
using Microsoft.AspNetCore.Http;

namespace HarnessHub.Transports.Http;

/// <summary>Enforces the same limit for known-length and chunked HTTP / MCP requests.</summary>
internal static class RequestBodyLimit
{
    public static BusinessException Exceeded(long limit = BusinessLimits.CommandBodyBytes) => new(
        BusinessErrorCodes.PayloadTooLarge,
        $"The request body exceeds {limit} bytes.",
        new Dictionary<string, object?> { ["limit_bytes"] = limit });

    public static void Apply(HttpContext context, long limit = BusinessLimits.CommandBodyBytes)
    {
        if (context.Request.ContentLength > limit)
        {
            throw Exceeded(limit);
        }

        context.Request.Body = new LimitedReadStream(context.Request.Body, limit);
    }

    private sealed class LimitedReadStream(Stream inner, long limit) : Stream
    {
        private readonly long totalLimit = limit;
        private long remaining = limit;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        private int Allow(int requested) => (int)Math.Min(requested, remaining + 1);
        private int Count(int count)
        {
            remaining -= count;
            if (remaining < 0)
            {
                throw Exceeded(totalLimit);
            }
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, Allow(count)));
        public override int Read(Span<byte> buffer) => Count(inner.Read(buffer[..Allow(buffer.Length)]));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer[..Allow(buffer.Length)], cancellationToken));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        // The server owns the underlying request stream.
    }
}
