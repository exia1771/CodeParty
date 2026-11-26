using System.IO;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Data;

/// <summary>Maps a confirmed receiver directory only when its machine is this desktop.</summary>
public static class ReceiverWorkspacePaths
{
    public static string? LocalPath(ReceiverWorkspaceReport? report, string? localHostName = null)
    {
        if (report is not { State: "ready", ActualPath: { Length: > 0 } path, HostName: { Length: > 0 } host }
            || !string.Equals(host, localHostName ?? Environment.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? mapped = report.PathKind switch
        {
            "windows" when Path.IsPathFullyQualified(path) => path,
            "wsl" when WorkspaceIndex.MapWslPath(path) != path => WorkspaceIndex.MapWslPath(path),
            "wsl" when path.StartsWith('/') && ValidDistro(report.WslDistro) =>
                $"\\\\wsl.localhost\\{report.WslDistro}{path.Replace('/', '\\')}",
            _ => null
        };
        if (mapped is null || !Path.IsPathFullyQualified(mapped) || WorkspaceIndex.IsPrivatePath(mapped))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(mapped);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool ValidDistro(string? distro) => !string.IsNullOrWhiteSpace(distro)
        && distro is not "." and not ".."
        && distro.IndexOfAny(['\\', '/', ':', '\0']) < 0;
}
