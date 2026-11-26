using System.Net;
using System.Net.Sockets;

namespace HarnessHub.Service;

internal static class ListenerAvailability
{
    public static void EnsureAvailable(string url)
    {
        var uri = new Uri(url);
        // Be conservative about sharing a port with a legacy host. This check happens before
        // database work; Kestrel still performs the authoritative bind during host startup.
        var listener = new TcpListener(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, uri.Port);
        try
        {
            listener.ExclusiveAddressUse = OperatingSystem.IsWindows();
            // On Unix, an orderly HTTP shutdown may leave accepted sockets in TIME_WAIT.
            // ReuseAddress permits a prompt restart; Listen still rejects a live listener.
            if (!OperatingSystem.IsWindows())
                listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            if (Socket.OSSupportsIPv6) listener.Server.DualMode = true;
            listener.Start();
        }
        finally
        {
            listener.Stop();
        }
    }
}
