using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Domain;

namespace HarnessHub.Application.Validation;

public static class CommandValidation
{
    public static void IdempotencyKey(string? key)
    {
        if (string.IsNullOrEmpty(key) ||
            key.Length > BusinessLimits.MaxIdempotencyKeyLength ||
            !key.All(c => c is >= '\x21' and <= '\x7E'))
        {
            throw Fail.Validation(
                $"idempotency_key must be 1-{BusinessLimits.MaxIdempotencyKeyLength} visible ASCII characters.",
                "idempotency_key");
        }
    }

    public static string Text(string? value, string field, int min, int max)
    {
        if (value is null || value.Length < min || value.Length > max || (min > 0 && string.IsNullOrWhiteSpace(value)))
        {
            throw Fail.Validation($"{field} must be {min}-{max} characters.", field);
        }

        return value;
    }

    public static string? OptionalText(string? value, string field, int max)
    {
        if (value is null)
        {
            return null;
        }

        if (value.Length > max)
        {
            throw Fail.Validation($"{field} must be at most {max} characters.", field);
        }

        return value;
    }

    public static string VisibleAscii(string? value, string field, int max)
    {
        if (string.IsNullOrEmpty(value) ||
            value.Length > max ||
            !value.All(c => c is >= '\x21' and <= '\x7E'))
        {
            throw Fail.Validation($"{field} must be 1-{max} visible ASCII characters.", field);
        }

        return value;
    }

    public static IReadOnlyList<Guid> Mentions(IReadOnlyList<Guid>? mentions)
    {
        if (mentions is null || mentions.Count == 0)
        {
            return Array.Empty<Guid>();
        }

        if (mentions.Count > BusinessLimits.TeamMembers || mentions.Any(id => id == Guid.Empty))
        {
            throw Fail.Validation($"mentions must contain at most {BusinessLimits.TeamMembers} member ids.", "mentions");
        }

        return mentions.Distinct().ToArray();
    }

    public static IReadOnlyList<string> Acceptance(IReadOnlyList<AcceptanceCriterion>? acceptance)
    {
        if (acceptance is null ||
            acceptance.Count is < 1 or > BusinessLimits.MaxAcceptanceItems)
        {
            throw Fail.Validation(
                $"acceptance must contain 1-{BusinessLimits.MaxAcceptanceItems} items.",
                "acceptance");
        }

        return acceptance.Select(item => Text(item.Text, "acceptance[].text", 1, 2000)).ToArray();
    }

    public static IReadOnlyList<TaskCheckDefinition> RequiredChecks(IReadOnlyList<RequiredCheck>? checks)
    {
        if (checks is null || checks.Count == 0)
        {
            return Array.Empty<TaskCheckDefinition>();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<TaskCheckDefinition>(checks.Count);
        foreach (var check in checks)
        {
            var checkId = VisibleAscii(check.CheckId, "required_checks[].check_id", 64);
            if (!seen.Add(checkId))
            {
                throw Fail.Validation("required_checks[].check_id must be unique.", "required_checks");
            }

            if (!EvidenceRules.AllowedKinds.Contains(check.EvidenceKind))
            {
                throw Fail.Validation("required_checks[].evidence_kind must be test, build, lint or manual.", "required_checks");
            }

            result.Add(new TaskCheckDefinition(checkId, check.EvidenceKind));
        }

        return result;
    }

    public static IReadOnlyList<EvidenceRecord> Evidence(IReadOnlyList<ArtifactEvidence>? evidence, string revisionDigest)
    {
        if (evidence is null || evidence.Count == 0)
        {
            return Array.Empty<EvidenceRecord>();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<EvidenceRecord>(evidence.Count);
        foreach (var item in evidence)
        {
            var checkId = VisibleAscii(item.CheckId, "evidence[].check_id", 64);
            if (!seen.Add(checkId))
            {
                throw Fail.Validation("evidence[].check_id must be unique.", "evidence");
            }

            if (!EvidenceRules.AllowedKinds.Contains(item.Kind))
            {
                throw Fail.Validation("evidence[].kind must be test, build, lint or manual.", "evidence");
            }

            if (!EvidenceRules.AllowedStatuses.Contains(item.Status))
            {
                throw Fail.Validation("evidence[].status must be passed, failed or unknown.", "evidence");
            }

            if (!string.Equals(item.RevisionDigest, revisionDigest, StringComparison.Ordinal))
            {
                throw Fail.Validation("evidence must reference the submitted revision_digest.", "evidence");
            }

            var record = new EvidenceRecord(
                checkId,
                item.Kind,
                item.Status,
                item.RevisionDigest,
                OptionalText(item.Command, "evidence[].command", 2000),
                item.ExitCode,
                OptionalText(item.ReportLocation, "evidence[].report_location", 500),
                OptionalText(item.PublicSummary, "evidence[].public_summary", 2000));

            if (!EvidenceRules.IsWellFormed(record))
            {
                throw Fail.Validation(
                    "passed test/build/lint evidence requires command and exit_code 0; manual evidence requires public_summary.",
                    "evidence");
            }

            result.Add(record);
        }

        return result;
    }

    public static IReadOnlyList<ReviewFindingRecord> Findings(IReadOnlyList<ReviewFinding>? findings)
    {
        if (findings is null || findings.Count == 0)
        {
            return Array.Empty<ReviewFindingRecord>();
        }

        if (findings.Count > 50)
        {
            throw Fail.Validation("findings must contain at most 50 items.", "findings");
        }

        return findings.Select(item => new ReviewFindingRecord(
            Text(item.Summary, "findings[].summary", 1, 2000),
            OptionalText(item.Severity, "findings[].severity", 32),
            OptionalText(item.Location, "findings[].location", 500))).ToArray();
    }
}
