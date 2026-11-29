using System.Text.RegularExpressions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.KeyVault;

namespace HarnessHub.Application.KeyVault;

internal static partial class KeyVaultSanitizer
{
    private static readonly char[] SecretPrefixMaskMarkers = [];

    [GeneratedRegex(@"(?i)\b(?:Bearer|Basic)\s+[A-Za-z0-9\-._~+/=]{6,}", RegexOptions.CultureInvariant)]
    private static partial Regex AuthHeaderTokenRegex();

    [GeneratedRegex(@"(?i)\b(?:authorization|x-api-key|api-key)\s*:\s*[^\s,;]{4,}", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderAssignmentRegex();

    [GeneratedRegex(@"(?i)([?&](?:token|access_token|api_key|apikey|password|secret|auth|key)=)[^&\s#]{1,}", RegexOptions.CultureInvariant)]
    private static partial Regex QuerySecretRegex();

    [GeneratedRegex(@"(?i)\b(?:hht|hhc)\.[0-9a-f]{32}\.[A-Za-z0-9_\-]{12,}|\bhhr_[A-Za-z0-9_\-]{12,}|\b(?:ghp|gho|github_pat|xoxb|xoxp)_[A-Za-z0-9_\-]{8,}|\b(?:sk|AIza)[A-Za-z0-9_\-]{10,}", RegexOptions.CultureInvariant)]
    private static partial Regex KnownSecretPrefixRegex();

    public static string ValidateKind(string? kind)
    {
        var normalized = kind?.Trim();
        return normalized switch
        {
            KeyVaultCredentialKinds.Token or
            KeyVaultCredentialKinds.ApiKey or
            KeyVaultCredentialKinds.UsernamePassword => normalized,
            _ => throw Fail.Validation("Credential kind must be token, api_key, or username_password.", "kind")
        };
    }

    public static string ValidateScopeKind(string? scopeKind)
    {
        var normalized = scopeKind?.Trim();
        return normalized switch
        {
            KeyVaultScopeKinds.AnyAuthorizedSession or
            KeyVaultScopeKinds.Project or
            KeyVaultScopeKinds.Branch => normalized,
            _ => throw Fail.Validation("Grant scope_kind must be any_authorized_session, project, or branch.", "scope_kind")
        };
    }

    public static string ValidateDisplayName(string? value)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrEmpty(normalized) || normalized.Length > KeyVaultContract.MaxDisplayNameChars ||
            normalized.Any(char.IsControl))
        {
            throw Fail.Validation(
                $"display_name must be 1-{KeyVaultContract.MaxDisplayNameChars} characters without control characters.",
                "display_name");
        }
        return normalized;
    }

    public static string? NormalizeAccountLabel(string? value)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrEmpty(normalized)) return null;
        if (normalized.Length > KeyVaultContract.MaxAccountLabelChars || normalized.Any(char.IsControl))
        {
            throw Fail.Validation(
                $"account_label must be at most {KeyVaultContract.MaxAccountLabelChars} characters without control characters.",
                "account_label");
        }
        return normalized;
    }

    public static string? NormalizeDescription(string? value)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrEmpty(normalized)) return null;
        if (normalized.Length > KeyVaultContract.MaxDescriptionChars ||
            normalized.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
        {
            throw Fail.Validation(
                $"description must be at most {KeyVaultContract.MaxDescriptionChars} characters.",
                "description");
        }
        return normalized;
    }

    public static IReadOnlyList<string> NormalizePurposes(IReadOnlyList<string>? purposes, bool requireNonEmpty, string field)
    {
        if (purposes is null || purposes.Count == 0)
        {
            if (requireNonEmpty) throw Fail.Validation("At least one allowed purpose is required.", field);
            return Array.Empty<string>();
        }

        if (purposes.Count > KeyVaultContract.MaxPurposesPerEntryOrGrant)
        {
            throw Fail.Validation($"At most {KeyVaultContract.MaxPurposesPerEntryOrGrant} purposes are allowed.", field);
        }

        var result = new List<string>(purposes.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in purposes)
        {
            var normalized = NormalizeSinglePurpose(raw, field);
            if (seen.Add(normalized)) result.Add(normalized);
        }
        if (requireNonEmpty && result.Count == 0)
            throw Fail.Validation("At least one allowed purpose is required.", field);
        return result;
    }

    public static string NormalizeSinglePurpose(string? raw, string field)
    {
        var trimmed = raw?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > KeyVaultContract.MaxPurposeChars ||
            trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            throw Fail.Validation(
                $"{field} entries must be 1-{KeyVaultContract.MaxPurposeChars} non-whitespace characters.",
                field);
        }
        return trimmed;
    }

    public static string? NormalizeConsumerKey(string? raw)
    {
        var trimmed = raw?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (trimmed.Length > 80 || trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw Fail.Validation("consumer_key must be 1-80 non-whitespace characters.", "consumer_key");
        return trimmed;
    }

    public static string? SanitizeNote(string? note, IEnumerable<string>? knownSecrets = null)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        var chars = note.Trim().Select(c => char.IsControl(c) ? ' ' : c).ToArray();
        var cleaned = new string(chars).Trim();
        if (cleaned.Length == 0) return null;

        if (knownSecrets is not null)
        {
            foreach (var secret in knownSecrets)
            {
                if (!string.IsNullOrEmpty(secret) && secret.Length >= 4)
                {
                    cleaned = cleaned.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
                }
            }
        }

        cleaned = AuthHeaderTokenRegex().Replace(cleaned, "[REDACTED]");
        cleaned = HeaderAssignmentRegex().Replace(cleaned, "[REDACTED]");
        cleaned = QuerySecretRegex().Replace(cleaned, "$1[REDACTED]");
        cleaned = KnownSecretPrefixRegex().Replace(cleaned, "[REDACTED]");

        if (cleaned.Length > KeyVaultContract.MaxNoteChars)
            cleaned = cleaned[..KeyVaultContract.MaxNoteChars];
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    public static void ValidateSecretValue(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > KeyVaultContract.MaxSecretChars || value.Any(char.IsControl))
        {
            throw Fail.Validation(
                $"Secret field '{field}' must be 1-{KeyVaultContract.MaxSecretChars} non-empty characters without control characters.",
                field);
        }
    }

    public static string? ComputeHint(string kind, string? token, string? apiKey, bool hasUsername, bool hasPassword) => kind switch
    {
        KeyVaultCredentialKinds.Token => MaskTokenHint(token),
        KeyVaultCredentialKinds.ApiKey => MaskTokenHint(apiKey),
        KeyVaultCredentialKinds.UsernamePassword => hasUsername && hasPassword ? "••••••••" : null,
        _ => null
    };

    private static string? MaskTokenHint(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        return value.Length >= 12 ? "••••" + value[^4..] : "••••••••";
    }
}
