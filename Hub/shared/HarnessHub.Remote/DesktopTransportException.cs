using System.Net;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Localization;

namespace HarnessHub.Remote;

public enum DesktopTransportError
{
    ProxyUnavailable,
    ProxyAuthenticationRequired,
    ProxyTunnelFailed,
    TlsFailure,
    Timeout,
    ServiceUnavailable
}

/// <summary>A local transport failure; it never changes the server's business protocol.</summary>
public sealed class DesktopTransportException : HarnessHubBusinessException
{
    public DesktopTransportException(DesktopTransportError error, bool usesProxy, bool retryable,
        HttpStatusCode? proxyStatusCode = null)
        : this(error, usesProxy, retryable, proxyStatusCode, language: null)
    {
    }

    public DesktopTransportException(DesktopTransportError error, bool usesProxy, bool retryable,
        HttpStatusCode? proxyStatusCode, string? language)
        : base(BusinessErrorCodes.ServiceUnreachable, Describe(error, language), retryable: retryable)
    {
        Error = error;
        UsesProxy = usesProxy;
        ProxyStatusCode = proxyStatusCode;
    }

    public DesktopTransportError Error { get; }
    public HttpStatusCode? ProxyStatusCode { get; }
    public bool UsesProxy { get; }

    private static string Describe(DesktopTransportError error, string? language)
    {
        if (HarnessLanguage.IsChinese(language))
        {
            return error switch
            {
                DesktopTransportError.ProxyUnavailable => "无法通过所配置的代理连接到服务。",
                DesktopTransportError.ProxyAuthenticationRequired => "代理服务器要求身份验证，当前暂不支持。",
                DesktopTransportError.ProxyTunnelFailed => "代理服务器无法建立所需的网络隧道。",
                DesktopTransportError.TlsFailure => "无法验证或建立安全连接。",
                DesktopTransportError.Timeout => "连接或请求已超时。",
                _ => "与服务端的连接已中断，或无法连接到服务端。"
            };
        }

        return error switch
        {
            DesktopTransportError.ProxyUnavailable => "The service could not be reached through the configured proxy.",
            DesktopTransportError.ProxyAuthenticationRequired => "The proxy requires authentication, which is not supported.",
            DesktopTransportError.ProxyTunnelFailed => "The proxy could not establish the requested tunnel.",
            DesktopTransportError.TlsFailure => "The secure connection could not be verified or established.",
            DesktopTransportError.Timeout => "The connection or request timed out.",
            _ => "The server connection was interrupted or the server could not be reached."
        };
    }
}
