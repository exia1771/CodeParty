using System.Security.Cryptography;
using System.Text;
using HarnessHub.Contracts.Admin;
using Microsoft.Win32;

namespace HarnessHub.Client.Data;

public static class ConnectorContractFields
{
    private static readonly Lazy<string?> CachedLocalDeviceFingerprint = new(ComputeLocalDeviceFingerprint);

    public static string? LocalDeviceFingerprint => CachedLocalDeviceFingerprint.Value;

    public static CreateConnectorCommand CreateCommand(
        string entryType,
        IReadOnlyList<string> capabilities,
        IReadOnlyList<Guid> projectAllowlist,
        string? displayName,
        string? localWorkspaceRoot) => new()
        {
            EntryType = entryType,
            Capabilities = capabilities,
            ProjectAllowlist = projectAllowlist,
            DisplayName = NormalizeOptional(displayName),
            LocalWorkspaceRoot = NormalizeOptional(localWorkspaceRoot)
        };

    public static ConnectorMetadata Read(ConnectorView connector) => new(
        NormalizeOptional(connector.DisplayName),
        NormalizeOptional(connector.LocalWorkspaceRoot),
        connector.IsReceiverOnline,
        NormalizeOptional(connector.ReceiverDefaultWorkspace),
        NormalizeOptional(connector.ReceiverPathKind),
        connector.ReceiverBrowseRoots ?? Array.Empty<string>(),
        NormalizeOptional(connector.ReceiverDeviceFingerprint),
        connector.ReceiverPending,
        connector.CanInvite);

    public static string? EffectiveDefaultWorkspace(ConnectorView connector, ConnectorMetadata? metadata = null)
    {
        var resolved = metadata ?? Read(connector);
        return resolved.ReceiverDefaultWorkspace ?? resolved.LocalWorkspaceRoot;
    }

    public static bool IsInvitable(ConnectorView connector, ConnectorMetadata? metadata = null)
    {
        if (connector.RevokedAt is not null)
        {
            return false;
        }

        var resolved = metadata ?? Read(connector);
        if (resolved.ReceiverPending)
        {
            return false;
        }

        if (resolved.CanInvite is { } canInvite)
        {
            return canInvite;
        }

        return resolved.IsReceiverOnline != false;
    }

    public static bool IsLocalWindows(ConnectorView connector, string? localDeviceFingerprint = null, ConnectorMetadata? metadata = null)
    {
        var resolved = metadata ?? Read(connector);
        if (!string.Equals(resolved.ReceiverPathKind, "windows", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var localFp = NormalizeOptional(localDeviceFingerprint ?? LocalDeviceFingerprint);
        return localFp is { Length: > 0 }
            && resolved.ReceiverDeviceFingerprint is { Length: > 0 } connectorFp
            && string.Equals(connectorFp, localFp, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A POSIX receiver can still be the local WSL machine. The desktop cannot prove that from
    /// the endpoint profile (WSL reports no MachineGuid and often defaults under /home), so a
    /// shared Windows folder is submitted as a candidate and the Receiver maps/validates it
    /// (a remote Linux host fails explicitly instead of silently using its default).
    /// </summary>
    public static bool IsPosixWorkspace(ConnectorView connector, ConnectorMetadata? metadata = null)
    {
        var resolved = metadata ?? Read(connector);
        return string.Equals(resolved.ReceiverPathKind, "posix", StringComparison.OrdinalIgnoreCase);
    }

    public static string? PathKindLabel(string? pathKind) => pathKind?.Trim().ToLowerInvariant() switch
    {
        "windows" => "Windows",
        "posix" => "Linux / WSL",
        _ => null
    };

    public static string PreferredName(ConnectorView connector, ConnectorMetadata? metadata = null)
    {
        var resolved = metadata ?? Read(connector);
        if (resolved.DisplayName is { Length: > 0 } displayName)
        {
            return displayName;
        }

        if (!string.IsNullOrWhiteSpace(connector.HarnessName))
        {
            var harness = connector.HarnessName.Trim();
            return string.IsNullOrWhiteSpace(connector.HarnessVersion)
                ? harness
                : $"{harness} {connector.HarnessVersion.Trim()}";
        }

        return connector.EntryType;
    }

    public static string ShortLabel(ConnectorView connector, ConnectorMetadata? metadata = null)
    {
        var resolved = metadata ?? Read(connector);
        var name = resolved.DisplayName is { Length: > 0 } displayName
            ? displayName
            : connector.HarnessName ?? connector.EntryType;
        return $"{name} · {ShortId(connector.ConnectorId)}";
    }

    public static string ShortId(Guid connectorId) => connectorId.ToString("N")[..8];

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ComputeLocalDeviceFingerprint()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            var raw = key?.GetValue("MachineGuid") as string;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            var payload = $"harnesshub-workspace-device-v1\n{raw.Trim().ToLowerInvariant()}";
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }
}

public sealed record ConnectorMetadata(
    string? DisplayName,
    string? LocalWorkspaceRoot,
    bool? IsReceiverOnline,
    string? ReceiverDefaultWorkspace = null,
    string? ReceiverPathKind = null,
    IReadOnlyList<string>? ReceiverBrowseRoots = null,
    string? ReceiverDeviceFingerprint = null,
    bool ReceiverPending = false,
    bool? CanInvite = null)
{
    public IReadOnlyList<string> ReceiverBrowseRoots { get; init; } = ReceiverBrowseRoots ?? Array.Empty<string>();
}
