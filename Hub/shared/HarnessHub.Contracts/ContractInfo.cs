namespace HarnessHub.Contracts;

public static class ContractInfo
{
    /// <summary>Business contract version. Protocol versions are tracked separately.</summary>
    public const string Version = "1.0";

    public const string ProductName = "Code Party";

    // Read compatibility for manifests and existing portable builds published before the rebrand.
    // New product metadata must always use ProductName.
    public const string LegacyProductName = "The Dialogues To Come";

    public static bool IsCompatibleProductName(string? name, StringComparison comparison = StringComparison.OrdinalIgnoreCase) =>
        string.Equals(name, ProductName, comparison) || string.Equals(name, LegacyProductName, comparison);

    public static string DisplayProductName(string name) =>
        IsCompatibleProductName(name) ? ProductName : name;

    public const string ApplicationVersion = "0.2.0";
}
