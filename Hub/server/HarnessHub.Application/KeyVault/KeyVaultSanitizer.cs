using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.KeyVault;

namespace HarnessHub.Application.KeyVault;

internal static partial class KeyVaultSanitizer
{
    private static readonly char[] SecretPrefixMaskMarkers = [];
    private static readonly IdnMapping AsciiIdn = new();

    [GeneratedRegex(@"(?i)\b(?:Bearer|Basic)\s+[A-Za-z0-9\-._~+/=]{6,}", RegexOptions.CultureInvariant)]
    private static partial Regex AuthHeaderTokenRegex();

    [GeneratedRegex(@"(?i)\b(?:authorization|x-api-key|api-key)\s*:\s*[^\s,;]{4,}", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderAssignmentRegex();

    [GeneratedRegex(@"(?i)([?&](?:token|access_token|api_key|apikey|password|secret|auth|key)=)[^&\s#]{1,}", RegexOptions.CultureInvariant)]
    private static partial Regex QuerySecretRegex();

    [GeneratedRegex(@"(?i)\b(?:hht|hhc)\.[0-9a-f]{32}\.[A-Za-z0-9_\-]{12,}|\bhhr_[A-Za-z0-9_\-]{12,}|\b(?:ghp|gho|github_pat|xox[bpars])[-_][A-Za-z0-9_\-]{8,}|\b(?:sk[-_][A-Za-z0-9_\-]{8,}|AIza[A-Za-z0-9_\-]{16,}|AKIA[0-9A-Z]{16})|-----BEGIN [A-Z0-9 ]{0,24}PRIVATE KEY-----", RegexOptions.CultureInvariant)]
    private static partial Regex KnownSecretPrefixRegex();

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$", RegexOptions.CultureInvariant)]
    private static partial Regex WebsiteDomainRegex();

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*$", RegexOptions.CultureInvariant)]
    private static partial Regex WebsiteHostRegex();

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

    public static string ValidateCategory(string? category, bool defaultToGeneral = true)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            if (defaultToGeneral) return KeyVaultEntryCategories.General;
            throw Fail.Validation("category must be general or website_account.", "category");
        }

        var normalized = category.Trim();
        return normalized switch
        {
            KeyVaultEntryCategories.General or
            KeyVaultEntryCategories.WebsiteAccount => normalized,
            _ => throw Fail.Validation("category must be general or website_account.", "category")
        };
    }

    public static string NormalizeSiteDomain(string? rawDomain, string field = "site_domain")
    {
        if (string.IsNullOrWhiteSpace(rawDomain))
            throw Fail.Validation($"{field} is required.", field);

        var trimmed = rawDomain.Trim();
        if (trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            trimmed.Contains('*', StringComparison.Ordinal) ||
            trimmed.Contains('/', StringComparison.Ordinal) ||
            trimmed.Contains('\\', StringComparison.Ordinal) ||
            trimmed.Contains('@', StringComparison.Ordinal) ||
            trimmed.Contains(':', StringComparison.Ordinal) ||
            trimmed.Contains('?', StringComparison.Ordinal) ||
            trimmed.Contains('#', StringComparison.Ordinal))
        {
            throw Fail.Validation($"{field} must be a valid website domain host without scheme, port, path, or wildcards.", field);
        }

        if (ContainsSecretPattern(trimmed))
            throw Fail.Validation("Website domain metadata must not contain credential patterns.", field);

        string ascii;
        try
        {
            ascii = AsciiIdn.GetAscii(trimmed).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            throw Fail.Validation($"{field} is not a valid domain host.", field);
        }

        if (ascii.Length == 0 ||
            ascii.Length > KeyVaultContract.MaxSiteDomainChars ||
            ascii.EndsWith('.') ||
            IPAddress.TryParse(ascii, out _) ||
            !WebsiteDomainRegex().IsMatch(ascii) ||
            IsDisallowedLocalOrReservedHost(ascii) ||
            ContainsSecretPattern(ascii))
        {
            throw Fail.Validation($"{field} must be a valid public/routable website domain host (IPs, localhost, and wildcards are rejected).", field);
        }

        return ascii;
    }

    public static (string SiteDomain, string SiteOrigin) NormalizeHttpsSiteOrigin(
        string? rawOrigin,
        string field = "site_origin")
    {
        if (string.IsNullOrWhiteSpace(rawOrigin))
            throw Fail.Validation($"{field} is required.", field);

        var trimmed = rawOrigin.Trim();
        if (trimmed.Length > KeyVaultContract.MaxSiteOriginChars ||
            trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            trimmed.Contains('\\', StringComparison.Ordinal) ||
            trimmed.Contains('@', StringComparison.Ordinal) ||
            trimmed.Contains('*', StringComparison.Ordinal) ||
            trimmed.Contains('?', StringComparison.Ordinal) ||
            trimmed.Contains('#', StringComparison.Ordinal))
        {
            throw Fail.Validation($"{field} must be an exact HTTPS origin without whitespace, userinfo, query, fragment, or wildcards (e.g. https://example.com).", field);
        }

        if (ContainsSecretPattern(trimmed))
            throw Fail.Validation("Website origin must not contain credential patterns.", field);

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            !string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal) ||
            uri.Port <= 0 ||
            uri.Port > 65535 ||
            uri.Port == 80)
        {
            throw Fail.Validation($"{field} must be an exact HTTPS origin without path, query, or fragment (e.g. https://example.com).", field);
        }

        var rawHost = uri.Host;
        if (string.IsNullOrEmpty(rawHost) || rawHost.StartsWith('[') || rawHost.EndsWith('.'))
            throw Fail.Validation($"{field} must specify a valid HTTPS domain host (IP literals are not allowed).", field);

        var siteDomain = NormalizeSiteDomain(string.IsNullOrEmpty(uri.IdnHost) ? rawHost : uri.IdnHost, field);
        var siteOrigin = uri.IsDefaultPort ? $"https://{siteDomain}" : $"https://{siteDomain}:{uri.Port}";
        if (siteOrigin.Length > KeyVaultContract.MaxSiteOriginChars || ContainsSecretPattern(siteOrigin))
            throw Fail.Validation($"{field} exceeds allowed length or contains invalid content.", field);

        return (siteDomain, siteOrigin);
    }

    /// <summary>
    /// Website-account storage boundary. Unlike the browsing/grant origin (HTTPS only), a saved
    /// account may point at an intranet HTTP address. This value is only a grouping/display key:
    /// it grants no network access and never authorizes browser_login.
    /// </summary>
    public static (string SiteDomain, string SiteOrigin) NormalizeWebsiteSiteOrigin(
        string? rawOrigin,
        string field = "site_origin")
    {
        if (string.IsNullOrWhiteSpace(rawOrigin))
            throw Fail.Validation($"{field} is required.", field);

        var trimmed = rawOrigin.Trim();
        if (trimmed.Length > KeyVaultContract.MaxSiteOriginChars ||
            trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            trimmed.Contains('\\', StringComparison.Ordinal) ||
            trimmed.Contains('@', StringComparison.Ordinal) ||
            trimmed.Contains('*', StringComparison.Ordinal) ||
            trimmed.Contains('?', StringComparison.Ordinal) ||
            trimmed.Contains('#', StringComparison.Ordinal))
        {
            throw Fail.Validation($"{field} must be an exact http(s) origin without whitespace, userinfo, query, fragment, or wildcards.", field);
        }

        if (ContainsSecretPattern(trimmed))
            throw Fail.Validation("Website origin must not contain credential patterns.", field);

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            !string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal) ||
            uri.Port <= 0 ||
            uri.Port > 65535 ||
            (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && uri.Port == 80))
        {
            throw Fail.Validation($"{field} must be an exact http(s) origin without path, query, or fragment (e.g. http://192.168.1.10:8080).", field);
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        var rawHost = uri.DnsSafeHost;
        var siteDomain = NormalizeWebsiteHost(rawHost, field);
        var isIpv6 = IPAddress.TryParse(siteDomain, out var parsed) &&
            parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
        var formattedDomain = isIpv6 ? $"[{siteDomain}]" : siteDomain;
        var defaultPort = scheme == Uri.UriSchemeHttps ? 443 : 80;
        var siteOrigin = uri.Port == defaultPort ? $"{scheme}://{formattedDomain}" : $"{scheme}://{formattedDomain}:{uri.Port}";
        if (siteOrigin.Length > KeyVaultContract.MaxSiteOriginChars || ContainsSecretPattern(siteOrigin))
            throw Fail.Validation($"{field} exceeds allowed length or contains invalid content.", field);

        return (siteDomain, siteOrigin);
    }

    /// <summary>Host key for saved website accounts: intranet names and IP literals are allowed.</summary>
    public static string NormalizeWebsiteHost(string? rawHost, string field = "site_domain")
    {
        if (string.IsNullOrWhiteSpace(rawHost))
            throw Fail.Validation($"{field} is required.", field);

        var trimmed = rawHost.Trim().Trim('[', ']');
        if (trimmed.Length == 0 ||
            trimmed.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            trimmed.Contains('*', StringComparison.Ordinal) ||
            trimmed.Contains('/', StringComparison.Ordinal) ||
            trimmed.Contains('\\', StringComparison.Ordinal) ||
            trimmed.Contains('@', StringComparison.Ordinal) ||
            trimmed.Contains(':', StringComparison.Ordinal) && !IPAddress.TryParse(trimmed, out _) ||
            trimmed.Contains('?', StringComparison.Ordinal) ||
            trimmed.Contains('#', StringComparison.Ordinal) ||
            trimmed.EndsWith('.'))
        {
            throw Fail.Validation($"{field} must be a valid website host without scheme, port, path, or wildcards.", field);
        }

        if (IPAddress.TryParse(trimmed, out var address))
        {
            var canonical = address.ToString();
            return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                ? canonical.ToLowerInvariant()
                : canonical;
        }

        string ascii;
        try
        {
            ascii = AsciiIdn.GetAscii(trimmed).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            throw Fail.Validation($"{field} is not a valid website host.", field);
        }

        if (ascii.Length == 0 ||
            ascii.Length > KeyVaultContract.MaxSiteDomainChars ||
            ascii.EndsWith('.') ||
            ContainsSecretPattern(ascii) ||
            !WebsiteHostRegex().IsMatch(ascii) ||
            ascii == "invalid" ||
            ascii.EndsWith(".invalid", StringComparison.Ordinal) ||
            ascii == "localhost.localdomain")
        {
            throw Fail.Validation($"{field} is not a valid website host.", field);
        }

        return ascii;
    }

    public static (string? SiteDomain, string? SiteOrigin) ValidateAndNormalizeWebsiteBinding(
        string category,
        string kind,
        string? rawOrigin,
        string? rawDomain)
    {
        if (category == KeyVaultEntryCategories.General)
        {
            if (!string.IsNullOrWhiteSpace(rawOrigin))
                throw Fail.Validation("site_origin is only allowed for website_account entries.", "site_origin");
            if (!string.IsNullOrWhiteSpace(rawDomain))
                throw Fail.Validation("site_domain is only allowed for website_account entries.", "site_domain");
            return (null, null);
        }

        if (kind != KeyVaultCredentialKinds.UsernamePassword)
            throw Fail.Validation("website_account entries must use credential kind username_password.", "kind");

        var (siteDomain, siteOrigin) = NormalizeWebsiteSiteOrigin(rawOrigin, "site_origin");
        if (!string.IsNullOrWhiteSpace(rawDomain))
        {
            var explicitDomain = NormalizeWebsiteHost(rawDomain, "site_domain");
            if (!string.Equals(explicitDomain, siteDomain, StringComparison.Ordinal))
                throw Fail.Validation("site_domain must match the domain host of site_origin.", "site_domain");
        }

        return (siteDomain, siteOrigin);
    }

    private static bool IsDisallowedLocalOrReservedHost(string asciiHost)
    {
        if (asciiHost.Equals("localhost", StringComparison.Ordinal) ||
            asciiHost.EndsWith(".localhost", StringComparison.Ordinal) ||
            asciiHost.EndsWith(".local", StringComparison.Ordinal) ||
            asciiHost.EndsWith(".internal", StringComparison.Ordinal) ||
            asciiHost.EndsWith(".home.arpa", StringComparison.Ordinal))
        {
            return true;
        }

        var lastDot = asciiHost.LastIndexOf('.');
        if (lastDot < 0 || lastDot == asciiHost.Length - 1) return true;
        var tld = asciiHost[(lastDot + 1)..];
        return tld.All(char.IsAsciiDigit);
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

    public static string? NormalizeAccountLabel(string? value, bool required = false)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            if (required)
                throw Fail.Validation("account_label is required for website_account entries.", "account_label");
            return null;
        }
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
                if (!string.IsNullOrEmpty(secret))
                    cleaned = RedactSpan(cleaned, secret.AsSpan());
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

    public static string? SanitizeNote(string? note, KeyVaultResolvedSecret? resolvedSecret)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        var cleaned = SanitizeNote(note);
        if (cleaned is null || resolvedSecret is null) return cleaned;

        cleaned = RedactSpan(cleaned, resolvedSecret.Token);
        cleaned = RedactSpan(cleaned, resolvedSecret.ApiKey);
        cleaned = RedactSpan(cleaned, resolvedSecret.Username);
        cleaned = RedactSpan(cleaned, resolvedSecret.Password);
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static string RedactSpan(string input, ReadOnlySpan<char> secret)
    {
        if (secret.IsEmpty || string.IsNullOrEmpty(input)) return input;
        var span = input.AsSpan();
        if (secret.Length < 4)
        {
            return span.Trim().Equals(secret.Trim(), StringComparison.OrdinalIgnoreCase)
                ? "[REDACTED]"
                : input;
        }
        var idx = span.IndexOf(secret, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return input;

        var sb = new System.Text.StringBuilder(input.Length);
        var pos = 0;
        while (pos < span.Length)
        {
            var match = span[pos..].IndexOf(secret, StringComparison.OrdinalIgnoreCase);
            if (match < 0)
            {
                sb.Append(span[pos..]);
                break;
            }
            sb.Append(span.Slice(pos, match));
            sb.Append("[REDACTED]");
            pos += match + secret.Length;
        }
        return sb.ToString();
    }

    public static void RejectSecretInMetadata(
        KeyVaultResolvedSecret resolvedSecret,
        string? noteOrReason,
        string noteFieldName = "note")
    {
        if (string.IsNullOrWhiteSpace(noteOrReason)) return;
        var valueSpan = noteOrReason.AsSpan();
        RejectSpanIfMatches(valueSpan, noteFieldName, resolvedSecret.Token);
        RejectSpanIfMatches(valueSpan, noteFieldName, resolvedSecret.ApiKey);
        RejectSpanIfMatches(valueSpan, noteFieldName, resolvedSecret.Username);
        RejectSpanIfMatches(valueSpan, noteFieldName, resolvedSecret.Password);
        if (ContainsSecretPattern(noteOrReason))
            throw Fail.Validation("Plaintext metadata fields and notes must not contain credential secret patterns or headers.", noteFieldName);
    }

    private static void RejectSpanIfMatches(ReadOnlySpan<char> value, string field, ReadOnlySpan<char> secret)
    {
        if (secret.IsEmpty) return;
        var trimmed = value.Trim();
        var trimmedSecret = secret.Trim();
        if (trimmed.Equals(trimmedSecret, StringComparison.OrdinalIgnoreCase) ||
            (secret.Length >= 4 && value.Contains(secret, StringComparison.OrdinalIgnoreCase)) ||
            (trimmedSecret.Length >= 4 && trimmed.Contains(trimmedSecret, StringComparison.OrdinalIgnoreCase)))
        {
            throw Fail.Validation("Plaintext metadata fields and notes must not contain credential secret values.", field);
        }
    }

    public static void RejectSecretInMetadata(
        IEnumerable<string?>? knownSecrets,
        string? displayName = null,
        string? accountLabel = null,
        string? description = null,
        IReadOnlyList<string>? purposes = null,
        string? noteOrReason = null,
        string noteFieldName = "note",
        string? siteDomain = null,
        string? siteOrigin = null)
    {
        var secrets = knownSecrets?
            .Where(s => !string.IsNullOrEmpty(s))
            .Select(s => s!)
            .Distinct(StringComparer.Ordinal)
            .ToArray()
            ?? Array.Empty<string>();

        RejectIfContainsSecretOrPattern(displayName, "display_name", secrets);
        RejectIfContainsSecretOrPattern(accountLabel, "account_label", secrets);
        RejectIfContainsSecretOrPattern(description, "description", secrets);
        RejectIfContainsSecretOrPattern(siteDomain, "site_domain", secrets);
        RejectIfContainsSecretOrPattern(siteOrigin, "site_origin", secrets);
        if (purposes is not null)
        {
            foreach (var purpose in purposes)
                RejectIfContainsSecretOrPattern(purpose, "allowed_purposes", secrets);
        }
        RejectIfContainsSecretOrPattern(noteOrReason, noteFieldName, secrets);
    }

    private static void RejectIfContainsSecretOrPattern(string? rawValue, string field, IReadOnlyList<string> secrets)
    {
        if (string.IsNullOrWhiteSpace(rawValue)) return;

        var valueSpan = rawValue.AsSpan();
        foreach (var secret in secrets)
            RejectSpanIfMatches(valueSpan, field, secret.AsSpan());

        if (ContainsSecretPattern(rawValue))
            throw Fail.Validation("Plaintext metadata fields and notes must not contain credential secret patterns or headers.", field);
    }

    private static bool ContainsSecretPattern(string value) =>
        AuthHeaderTokenRegex().IsMatch(value) ||
        HeaderAssignmentRegex().IsMatch(value) ||
        QuerySecretRegex().IsMatch(value) ||
        KnownSecretPrefixRegex().IsMatch(value);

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

    public static string? ComputeUsernameHint(string? username)
    {
        if (string.IsNullOrWhiteSpace(username)) return null;
        var trimmed = username.Trim();
        if (trimmed.Length < 4) return "••••";

        var atIndex = trimmed.IndexOf('@');
        if (atIndex > 0 && atIndex < trimmed.Length - 1 && trimmed.IndexOf('@', atIndex + 1) < 0)
        {
            var local = trimmed[..atIndex];
            return local.Length >= 2 ? $"{local[0]}••••@••••" : "••••@••••";
        }

        return trimmed.Length >= 6
            ? $"{trimmed[0]}••••{trimmed[^1]}"
            : $"{trimmed[0]}••••";
    }

    private static string? MaskTokenHint(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        return value.Length >= 12 ? "••••" + value[^4..] : "••••••••";
    }
}
