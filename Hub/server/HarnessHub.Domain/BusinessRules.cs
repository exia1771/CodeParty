using System.Globalization;
using System.Text.RegularExpressions;

namespace HarnessHub.Domain;

public static class BusinessLimits
{
    public const int MaxTitleLength = 200;
    public const int MaxNameLength = 80;
    public const int MaxBodyLength = 32_000;
    public const int MaxAcceptanceItems = 20;
    public const int MaxIdempotencyKeyLength = 128;
    public const int MaxClientMessageIdLength = 128;
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;
    public const int TeamMembers = 16;
    public const int ActiveRunsPerProject = 16;
    public const int RootTaskDescendants = 500;
    public const int SpanDepth = 8;
    public const int SpansPerRun = 128;
    // The request budget stays 64 MiB. Twelve 10 MiB inline attachments would need about 160 MiB
    // after base64 encoding, so the 12-item count limit does not raise this byte budget; larger
    // batches need the per-file staged upload design.
    public const int CommandBodyBytes = 64 * 1024 * 1024;
    public const int TelemetryReportBytes = 32 * 1024;

    /// <summary>messages.send attachments (acp-participation §16): a file read from the group's folder.</summary>
    public const int MaxAttachmentBytes = 10 * 1024 * 1024;

    /// <summary>An attachment given inline as data_base64, decoded; also works without a group folder.</summary>
    public const int MaxInlineAttachmentBytes = MaxAttachmentBytes;

    /// <summary>
    /// Most attachments on one messages.send. The count limit is 12; the 64 MiB request budget still
    /// bounds the total inline bytes, so twelve full 10 MiB files need the staged upload design.
    /// </summary>
    public const int MaxAttachmentsPerMessage = 12;

    public const int MaxAttachmentNameLength = 200;

    // Explicit MCP reads budget decoded bytes. The hard total bounds base64 expansion as well.
    public const int DefaultMcpAttachmentBytes = 5 * 1024 * 1024;
    public const int MaxMcpAttachmentTotalBytes = 10 * 1024 * 1024;
}

public static class EvidenceRules
{
    public static readonly IReadOnlySet<string> AllowedKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "test",
        "build",
        "lint",
        "manual"
    };

    public static readonly IReadOnlySet<string> AllowedStatuses = new HashSet<string>(StringComparer.Ordinal)
    {
        "passed",
        "failed",
        "unknown"
    };

    public static bool IsWellFormed(EvidenceRecord evidence)
    {
        if (!AllowedKinds.Contains(evidence.Kind) || !AllowedStatuses.Contains(evidence.Status))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(evidence.RevisionDigest))
        {
            return false;
        }

        if (evidence.Status != "passed")
        {
            return true;
        }

        return evidence.Kind switch
        {
            "manual" => !string.IsNullOrWhiteSpace(evidence.PublicSummary),
            _ => !string.IsNullOrWhiteSpace(evidence.Command) && evidence.ExitCode == 0
        };
    }

    /// <summary>
    /// A required check is satisfied only by passed evidence for this exact artifact revision
    /// and the declared evidence kind. This validates structure and linkage, not execution truth.
    /// </summary>
    public static bool IsSatisfied(TaskCheckDefinition check, Artifact artifact)
    {
        return artifact.Evidence.Any(evidence =>
            string.Equals(evidence.CheckId, check.CheckId, StringComparison.Ordinal) &&
            string.Equals(evidence.Kind, check.EvidenceKind, StringComparison.Ordinal) &&
            string.Equals(evidence.Status, "passed", StringComparison.Ordinal) &&
            string.Equals(evidence.RevisionDigest, artifact.RevisionDigest, StringComparison.Ordinal) &&
            IsWellFormed(evidence));
    }
}

public static class CostAmount
{
    private static readonly Regex Pattern = new(
        "^(0|[1-9][0-9]{0,11})(\\.[0-9]{1,9})?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool TryParse(string? text, out decimal value)
    {
        value = 0m;
        if (text is null || !Pattern.IsMatch(text))
        {
            return false;
        }

        return decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    }

    public static string Format(decimal value)
    {
        var text = value.ToString("0.############################", CultureInfo.InvariantCulture);
        return text.Length == 0 ? "0" : text;
    }
}

public static class TaskTreeRules
{
    /// <summary>Rejects self, duplicate and already-existing edges. Callers validate scope separately.</summary>
    public static bool HasDuplicates(IEnumerable<Guid> dependencies, Guid taskId, out Guid duplicate)
    {
        duplicate = Guid.Empty;
        var seen = new HashSet<Guid> { taskId };
        foreach (var dependency in dependencies)
        {
            if (!seen.Add(dependency))
            {
                duplicate = dependency;
                return true;
            }
        }

        return false;
    }
}
