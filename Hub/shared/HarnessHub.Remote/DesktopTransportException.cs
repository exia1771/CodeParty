using System.Net;
using HarnessHub.Contracts.Errors;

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
        : base(BusinessErrorCodes.ServiceUnreachable, Describe(error), retryable: retryable)
    {
        Error = error;
        UsesProxy = usesProxy;
        ProxyStatusCode = proxyStatusCode;
    }

    public DesktopTransportError Error { get; }
    public HttpStatusCode? ProxyStatusCode { get; }
    public bool UsesProxy { get; }

    private static string Describe(DesktopTransportError error) => error switch
    {
        DesktopTransportError.ProxyUnavailable => "The service could not be reached through the configured proxy.",
        DesktopTransportError.ProxyAuthenticationRequired => "The proxy requires authentication, which is not supported.",
        DesktopTransportError.ProxyTunnelFailed => "The proxy could not establish the requested tunnel.",
        DesktopTransportError.TlsFailure => "The secure connection could not be verified or established.",
        DesktopTransportError.Timeout => "The connection or request timed out.",
        _ => "The server connection was interrupted or the server could not be reached."
    };
}
