using System.Text.RegularExpressions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Validation;

/// <summary>
/// Field rules of docs/contracts/receiver-discovery.md §2–§4: every string is trimmed and may not
/// contain control characters; violations name the field. Error messages never echo the value.
/// </summary>
public static partial class DiscoveryValidation
{
    [GeneratedRegex(@"^[A-Za-z0-9_-]{43,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ProposedTokenPattern();

    [GeneratedRegex(@"^[a-z][a-z0-9_-]{0,31}\z", RegexOptions.CultureInvariant)]
    private static partial Regex EntryTypePattern();

    /// <summary>Trimmed text of min..max characters without control characters.</summary>
    public static string Text(string? value, string field, int min, int max)
    {
        var trimmed = value?.Trim();
        if (trimmed is null || trimmed.Length < min || trimmed.Length > max || HasControlCharacters(trimmed))
        {
            throw Fail.Validation($"{field} must be {min}-{max} characters without control characters.", field);
        }

        return trimmed;
    }

    /// <summary>Optional trimmed text; absent or blank becomes null.</summary>
    public static string? OptionalText(string? value, string field, int max)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        if (trimmed.Length > max || HasControlCharacters(trimmed))
        {
            throw Fail.Validation($"{field} must be at most {max} characters without control characters.", field);
        }

        return trimmed;
    }

    public static string ProposedToken(string? value)
    {
        var trimmed = value?.Trim();
        if (trimmed is null || !ProposedTokenPattern().IsMatch(trimmed))
        {
            throw Fail.Validation("proposed_token must be 43-128 characters of A-Z, a-z, 0-9, '_' or '-'.", "proposed_token");
        }

        return trimmed;
    }

    /// <summary>
    /// Validates every self-reported field except the token digest, which the caller computes.
    /// </summary>
    public static ReceiverAnnouncement Announcement(ReceiverAnnounceCommand command, string proposedTokenDigest)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.InstallationId == Guid.Empty)
        {
            throw Fail.Validation("installation_id must be a non-empty UUID.", "installation_id");
        }

        if (command.Harness is null)
        {
            throw Fail.Validation("harness is required.", "harness");
        }

        var harnessName = Text(command.Harness.Name, "harness.name", 1, ReceiverDiscoveryRules.MaxNameLength);
        var harnessVersion = OptionalText(command.Harness.Version, "harness.version", ReceiverDiscoveryRules.MaxVersionLength);

        string? receiverName = null;
        string? receiverVersion = null;
        if (command.Receiver is not null)
        {
            receiverName = Text(command.Receiver.Name, "receiver.name", 1, ReceiverDiscoveryRules.MaxNameLength);
            receiverVersion = OptionalText(command.Receiver.Version, "receiver.version", ReceiverDiscoveryRules.MaxVersionLength);
        }

        var host = OptionalText(command.Host, "host", ReceiverDiscoveryRules.MaxHostLength);
        var suggestedName = OptionalText(command.SuggestedName, "suggested_name", ReceiverDiscoveryRules.MaxNameLength);

        var entryType = command.EntryType?.Trim();
        if (string.IsNullOrEmpty(entryType))
        {
            entryType = ReceiverDiscoveryRules.DefaultEntryType;
        }
        else if (!EntryTypePattern().IsMatch(entryType))
        {
            throw Fail.Validation("entry_type must match ^[a-z][a-z0-9_-]{0,31}$.", "entry_type");
        }

        var rawCapabilities = command.Capabilities ?? Array.Empty<string>();
        if (rawCapabilities.Count > ReceiverDiscoveryRules.MaxCapabilities)
        {
            throw Fail.Validation(
                $"capabilities must contain at most {ReceiverDiscoveryRules.MaxCapabilities} items.",
                "capabilities");
        }

        var capabilities = rawCapabilities
            .Select(item => Text(item, "capabilities", 1, ReceiverDiscoveryRules.MaxCapabilityLength))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(item => item, StringComparer.Ordinal)
            .ToArray();

        return new ReceiverAnnouncement(
            harnessName,
            harnessVersion,
            receiverName,
            receiverVersion,
            host,
            suggestedName,
            entryType,
            capabilities,
            proposedTokenDigest);
    }

    private static bool HasControlCharacters(string value) => value.Any(char.IsControl);
}
