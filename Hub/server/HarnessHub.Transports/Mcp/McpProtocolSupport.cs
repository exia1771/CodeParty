namespace HarnessHub.Transports.Mcp;

/// <summary>
/// Protocol revisions supported by the locked official SDK (ModelContextProtocol 2.3.0).
/// Keep this list in sync with the SDK release notes when the package is upgraded.
/// </summary>
public static class McpProtocolSupport
{
    public const string November2025 = "2025-11-25";
    public const string July2026 = "2026-07-28";

    public static IReadOnlyList<string> Versions { get; } = new[] { November2025, July2026 };
}
