using System.Net;
using System.Net.Http.Headers;
using HarnessHub.Contracts.Localization;

namespace HarnessHub.Remote;

/// <summary>
/// Shared bounded HTTP text reader, Range-resumable file downloader, and transport error mapper
/// for public unauthenticated endpoints (both Hub updates and official GitHub Releases).
/// </summary>
internal static class PublicHttpTransfer
{
    internal const int ReadBufferBytes = 64 * 1024;
    internal static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan RequestHeaderTimeout = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan StreamIdleTimeout = TimeSpan.FromSeconds(30);

    internal static async Task<(HttpStatusCode StatusCode, string? Body)> ReadBoundedTextAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> sendAsync,
        int maxBytes,
        Func<string?> currentLanguage,
        bool usesProxy,
        CancellationToken cancellationToken)
    {
        var currentLang = currentLanguage();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(RequestHeaderTimeout);
        using var response = await sendAsync(linked.Token);

        if (response.StatusCode == HttpStatusCode.NotFound)
            return (HttpStatusCode.NotFound, null);

        if (!response.IsSuccessStatusCode)
            throw new DesktopPublicHttpException(response.StatusCode, HarnessLanguage.PickOrBaseline(currentLang,
                $"请求失败（HTTP {(int)response.StatusCode}）。",
                $"请求失败（HTTP {(int)response.StatusCode}）。",
                $"Request failed (HTTP {(int)response.StatusCode})."));

        if (response.Content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
            throw new InvalidDataException(HarnessLanguage.PickOrBaseline(currentLang,
                $"响应体积超过限制（{maxBytes} 字节）。",
                $"响应体积超过限制（{maxBytes} 字节）。",
                $"Response size exceeds the limit ({maxBytes} bytes)."));

        await using var stream = await ReadStreamAsync(response, linked.Token, cancellationToken, currentLang, usesProxy);
        using var bounded = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await ReadWithIdleTimeoutAsync(stream, buffer, linked.Token, cancellationToken, currentLang, usesProxy);
            if (read == 0) break;
            if (bounded.Length + read > maxBytes)
                throw new InvalidDataException(HarnessLanguage.PickOrBaseline(currentLang,
                    $"响应体积超过限制（{maxBytes} 字节）。",
                    $"响应体积超过限制（{maxBytes} 字节）。",
                    $"Response size exceeds the limit ({maxBytes} bytes)."));
            bounded.Write(buffer, 0, read);
        }

        return (response.StatusCode, System.Text.Encoding.UTF8.GetString(bounded.GetBuffer(), 0, (int)bounded.Length));
    }

    internal static async Task DownloadWithRangeResumeAsync(
        Func<long, CancellationToken, Task<HttpResponseMessage>> sendRangeAsync,
        string partFilePath,
        long expectedSizeBytes,
        Func<string?> currentLanguage,
        bool usesProxy,
        IProgress<DesktopDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedSizeBytes);
        var directory = Path.GetDirectoryName(partFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var retriedAfterRangeReset = false;
        while (true)
        {
            long existingBytes = 0;
            if (File.Exists(partFilePath))
            {
                existingBytes = new FileInfo(partFilePath).Length;
                if (existingBytes == expectedSizeBytes)
                {
                    progress?.Report(new DesktopDownloadProgress(expectedSizeBytes, expectedSizeBytes));
                    return;
                }

                if (existingBytes > expectedSizeBytes)
                {
                    File.Delete(partFilePath);
                    existingBytes = 0;
                }
            }

            var currentLang = currentLanguage();
            using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            headerTimeout.CancelAfter(RequestHeaderTimeout);
            using var response = await sendRangeAsync(existingBytes, headerTimeout.Token);

            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingBytes > 0 && !retriedAfterRangeReset)
            {
                File.Delete(partFilePath);
                retriedAfterRangeReset = true;
                continue;
            }

            if (!response.IsSuccessStatusCode)
                throw new DesktopPublicHttpException(response.StatusCode, HarnessLanguage.PickOrBaseline(currentLang,
                    $"下载失败（HTTP {(int)response.StatusCode}）。",
                    $"下载失败（HTTP {(int)response.StatusCode}）。",
                    $"Download failed (HTTP {(int)response.StatusCode})."));

            var append = false;
            long written = 0;
            if (response.StatusCode == HttpStatusCode.PartialContent && existingBytes > 0)
            {
                var range = response.Content.Headers.ContentRange;
                if (range is not { From: { } from } || from != existingBytes ||
                    (range.Length is { } totalLength && totalLength != expectedSizeBytes))
                {
                    if (!retriedAfterRangeReset)
                    {
                        File.Delete(partFilePath);
                        retriedAfterRangeReset = true;
                        continue;
                    }

                    throw new InvalidDataException(HarnessLanguage.PickOrBaseline(currentLang,
                        "服务端返回的分段范围与本地断点不一致。",
                        "服务端返回的分段范围与本地断点不一致。",
                        "The byte range returned by the server does not match the local resume offset."));
                }

                append = true;
                written = existingBytes;
            }
            else if (response.Content.Headers.ContentLength is { } contentLength && contentLength != expectedSizeBytes)
            {
                throw new InvalidDataException(HarnessLanguage.PickOrBaseline(currentLang,
                    "更新包大小与清单声明不一致。",
                    "更新包大小与清单声明不一致。",
                    "The package size does not match the size declared in the manifest."));
            }

            progress?.Report(new DesktopDownloadProgress(written, expectedSizeBytes));
            await using var remoteStream = await ReadStreamAsync(response, headerTimeout.Token, cancellationToken, currentLang, usesProxy);
            await using var fileStream = new FileStream(
                partFilePath,
                append ? FileMode.Append : FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                ReadBufferBytes,
                useAsync: true);

            var buffer = new byte[ReadBufferBytes];
            while (true)
            {
                using var idleTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                idleTimeout.CancelAfter(StreamIdleTimeout);
                var read = await ReadWithIdleTimeoutAsync(remoteStream, buffer, idleTimeout.Token, cancellationToken, currentLang, usesProxy);
                if (read == 0) break;

                if (written + read > expectedSizeBytes)
                {
                    await fileStream.DisposeAsync();
                    try { File.Delete(partFilePath); } catch (IOException) { }
                    throw new InvalidDataException(HarnessLanguage.PickOrBaseline(currentLang,
                        "更新包实际字节数超过清单声明的大小。",
                        "更新包实际字节数超过清单声明的大小。",
                        "The downloaded package exceeds the size declared in the manifest."));
                }

                await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                written += read;
                progress?.Report(new DesktopDownloadProgress(written, expectedSizeBytes));
            }

            await fileStream.FlushAsync(cancellationToken);
            return;
        }
    }

    internal static async Task<HttpResponseMessage> SendMappedAsync(
        HttpClient client,
        HttpRequestMessage request,
        CancellationToken linkedToken,
        CancellationToken callerToken,
        string? currentLang,
        bool usesProxy)
    {
        try
        {
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedToken);
            if (usesProxy && response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
            {
                response.Dispose();
                throw new DesktopTransportException(DesktopTransportError.ProxyAuthenticationRequired, true, false, response.StatusCode, currentLang);
            }

            return response;
        }
        catch (DesktopTransportException)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            callerToken.ThrowIfCancellationRequested();
            throw TransportFailure(exception, currentLang, usesProxy);
        }
        catch (IOException)
        {
            callerToken.ThrowIfCancellationRequested();
            throw Unreachable(currentLang, usesProxy);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw TimedOut(currentLang, usesProxy);
        }
    }

    internal static async Task<Stream> ReadStreamAsync(
        HttpResponseMessage response,
        CancellationToken linkedToken,
        CancellationToken callerToken,
        string? currentLang,
        bool usesProxy)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(linkedToken);
        }
        catch (HttpRequestException exception)
        {
            callerToken.ThrowIfCancellationRequested();
            throw TransportFailure(exception, currentLang, usesProxy);
        }
        catch (IOException)
        {
            callerToken.ThrowIfCancellationRequested();
            throw Unreachable(currentLang, usesProxy);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw TimedOut(currentLang, usesProxy);
        }
    }

    internal static async Task<int> ReadWithIdleTimeoutAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken linkedToken,
        CancellationToken callerToken,
        string? currentLang,
        bool usesProxy)
    {
        try
        {
            return await stream.ReadAsync(buffer.AsMemory(), linkedToken);
        }
        catch (HttpRequestException exception)
        {
            callerToken.ThrowIfCancellationRequested();
            throw TransportFailure(exception, currentLang, usesProxy);
        }
        catch (IOException)
        {
            callerToken.ThrowIfCancellationRequested();
            throw Unreachable(currentLang, usesProxy);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw TimedOut(currentLang, usesProxy);
        }
    }

    internal static bool IsRedirect(HttpStatusCode status) =>
        (int)status is >= 300 and < 400;

    internal static DesktopTransportException Unreachable(string? currentLang, bool usesProxy) =>
        new(DesktopTransportError.ServiceUnavailable, usesProxy, true, null, currentLang);

    internal static DesktopTransportException TimedOut(string? currentLang, bool usesProxy) =>
        new(DesktopTransportError.Timeout, usesProxy, true, null, currentLang);

    internal static DesktopTransportException TransportFailure(HttpRequestException exception, string? currentLang, bool usesProxy)
    {
        if (exception.HttpRequestError == HttpRequestError.SecureConnectionError)
            return new(DesktopTransportError.TlsFailure, usesProxy, false, null, currentLang);
        if (usesProxy && exception.HttpRequestError == HttpRequestError.ProxyTunnelError)
        {
            var status = exception.StatusCode;
            if (status == HttpStatusCode.ProxyAuthenticationRequired)
                return new(DesktopTransportError.ProxyAuthenticationRequired, true, false, status, currentLang);
            var retryable = status is null || (int)status is 408 or 429 or >= 500;
            return new(DesktopTransportError.ProxyTunnelFailed, true, retryable, status, currentLang);
        }

        if (usesProxy && exception.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError)
            return new(DesktopTransportError.ProxyUnavailable, true, true, null, currentLang);

        return Unreachable(currentLang, usesProxy);
    }
}
