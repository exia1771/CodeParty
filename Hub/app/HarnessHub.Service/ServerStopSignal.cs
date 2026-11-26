using System.Security.Cryptography;
using System.Text;

namespace HarnessHub.Service;

/// <summary>Graceful stop for a same-session development server. Installed services use SCM Stop.</summary>
internal sealed class ServerStopSignal(ServerSettings settings, IHostApplicationLifetime lifetime) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
        return Task.Run(() =>
        {
            using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, Name(settings.DataDirectory));
            if (WaitHandle.WaitAny(new[] { signal, stoppingToken.WaitHandle }) == 0)
                lifetime.StopApplication();
        }, CancellationToken.None);
    }

    public static int RequestStop(string directory)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Use the platform service manager or SIGTERM.");
        try
        {
            using var signal = EventWaitHandle.OpenExisting(Name(directory));
            signal.Set();
            return 0;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            Console.Error.WriteLine("No server in this logon session owns that data directory. Installed Windows services must be stopped through the service manager.");
            return 2;
        }
    }

    private static string Name(string directory) => @"Local\HarnessHub.Server.Stop." +
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(directory).ToUpperInvariant())))[..24];
}
