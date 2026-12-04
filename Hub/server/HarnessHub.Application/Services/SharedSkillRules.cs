using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal static class SharedSkillRules
{
    internal const string Prefix = "shared-skill-";
    internal const int MaxSkillsPerTeam = 128;
    internal const int MaxFilesPerSkill = 256;
    internal const int MaxTotalBytesPerSkill = 4 * 1024 * 1024;
    internal const int MaxMentionsPerMessage = 16;

    internal sealed record ValidatedSkillBundle(
        IReadOnlyList<ValidatedSkillFile> Files,
        string DefinitionVersion,
        int TotalBytes);

    internal sealed record ValidatedSkillFile(
        string Path,
        string ContentBase64,
        int ByteSize,
        string Sha256);

    internal static string ExtensionId(SharedSkill row) =>
        $"{Prefix}{row.Id:N}-v{row.Version.ToString(CultureInfo.InvariantCulture)}";

    internal static SharedSkillView View(SharedSkill row) => new()
    {
        SkillId = row.Id,
        TeamId = row.TeamId,
        Version = row.Version,
        ExtensionId = ExtensionId(row),
        DefinitionVersion = row.DefinitionVersion,
        DisplayName = row.DisplayName,
        Description = row.Description,
        Enabled = row.Enabled,
        FileCount = row.FileCount,
        TotalBytes = row.TotalBytes,
        CreatedAt = row.CreatedAt,
        UpdatedAt = row.UpdatedAt
    };

    internal static SharedSkillDetailView Detail(SharedSkill row, IEnumerable<SharedSkillFile> files) => new()
    {
        Skill = View(row),
        Files = files.OrderBy(item => item.Path, StringComparer.Ordinal).Select(item => new SharedSkillFileView
        {
            Path = item.Path,
            ContentBase64 = item.ContentBase64,
            ByteSize = item.ByteSize,
            Sha256 = item.Sha256
        }).ToArray()
    };

    internal static IReadOnlyList<SharedSkillView> Catalog(IDataSession session, Guid teamId, bool enabledOnly = false) =>
        session.QueryNoTracking<SharedSkill>()
            .Where(row => row.TeamId == teamId && row.DeletedAt == null && (!enabledOnly || row.Enabled))
            .OrderBy(row => row.CreatedAt).ThenBy(row => row.Id)
            .ToList()
            .Select(View)
            .ToArray();

    internal static void ValidateMetadata(string? displayName, string? description)
    {
        ReceiverModelSettingsRules.Text(displayName, "display_name", 200, false);
        if (description is not null) ReceiverModelSettingsRules.Text(description, "description", 1000, true);
    }

    /// <summary>
    /// Validates a Skill bundle: rejects path traversal, drive/absolute paths, symlinks/control chars,
    /// duplicate or case-colliding paths, missing SKILL.md, and oversized payloads; computes a deterministic SHA-256 digest.
    /// </summary>
    private static readonly char[] InvalidWindowsSegmentChars = ['<', '>', ':', '"', '|', '?', '*'];
    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    internal static ValidatedSkillBundle ValidateBundle(IReadOnlyList<SharedSkillFileInput>? files)
    {
        if (files is null || files.Count == 0 || files.Count > MaxFilesPerSkill)
            throw Fail.Validation($"A Skill bundle must contain between 1 and {MaxFilesPerSkill} files.", "files");

        var seenCaseInsensitive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directorySpellings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<ValidatedSkillFile>(files.Count);
        var totalBytes = 0;
        var hasSkillMd = false;

        for (var index = 0; index < files.Count; index++)
        {
            var entry = files[index];
            if (entry is null) throw Fail.Validation("Invalid Skill file entry.", $"files[{index}]");
            var relativePath = ValidateRelativePath(entry.Path, $"files[{index}].path");
            if (!seenCaseInsensitive.Add(relativePath))
                throw Fail.Validation($"Duplicate or case-colliding Skill file path: {relativePath}.", $"files[{index}].path");

            var segments = relativePath.Split('/');
            for (var depth = 1; depth < segments.Length; depth++)
            {
                var dirPath = string.Join('/', segments.Take(depth));
                if (directorySpellings.TryGetValue(dirPath, out var existingDir))
                {
                    if (!string.Equals(existingDir, dirPath, StringComparison.Ordinal))
                        throw Fail.Validation($"Skill directory casing conflict: {dirPath} vs {existingDir}.", $"files[{index}].path");
                }
                else
                {
                    directorySpellings[dirPath] = dirPath;
                }
            }

            if (string.Equals(relativePath, "SKILL.md", StringComparison.Ordinal))
                hasSkillMd = true;

            if (entry.ContentBase64 is null)
                throw Fail.Validation("Skill file content is required.", $"files[{index}].content_base64");

            byte[] bytes;
            try { bytes = Convert.FromBase64String(entry.ContentBase64); }
            catch (FormatException)
            {
                throw Fail.Validation("Skill file content must be valid base64.", $"files[{index}].content_base64");
            }

            if (totalBytes + bytes.Length > MaxTotalBytesPerSkill)
                throw Fail.Validation($"Total Skill bundle size exceeds {MaxTotalBytesPerSkill} bytes.", "files");
            totalBytes += bytes.Length;

            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            normalized.Add(new ValidatedSkillFile(relativePath, Convert.ToBase64String(bytes), bytes.Length, sha256));
        }

        // Prevent a file path from colliding with a parent directory name of another file (case-insensitively).
        foreach (var file in normalized)
        {
            if (directorySpellings.ContainsKey(file.Path))
                throw Fail.Validation($"Skill file path conflicts with a directory name: {file.Path}.", "files");
        }

        if (!hasSkillMd)
            throw Fail.Validation("A Skill bundle must contain SKILL.md at its root.", "files");

        normalized.Sort((left, right) => StringComparer.Ordinal.Compare(left.Path, right.Path));
        return new ValidatedSkillBundle(normalized, BundleDigest(normalized), totalBytes);
    }

    internal static string BundleDigest(IEnumerable<ValidatedSkillFile> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void AppendUtf8(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            hash.AppendData(bytes);
        }

        AppendUtf8("shared-skill-bundle-v1\n");
        foreach (var file in files.OrderBy(item => item.Path, StringComparer.Ordinal))
        {
            var pathByteLen = Encoding.UTF8.GetByteCount(file.Path).ToString(CultureInfo.InvariantCulture);
            var byteSize = file.ByteSize.ToString(CultureInfo.InvariantCulture);
            AppendUtf8($"{pathByteLen}:{file.Path}\n{byteSize}:{file.Sha256}\n");
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static string ValidateRelativePath(string? raw, string field)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 512)
            throw Fail.Validation("A relative POSIX file path (1-512 chars) is required.", field);
        if (raw.Contains('\\') || raw.StartsWith('/') || raw.EndsWith('/') || raw.Contains(':'))
            throw Fail.Validation("Skill file paths must be relative POSIX paths without drive prefixes or backslashes.", field);
        foreach (var ch in raw)
        {
            if (char.IsControl(ch))
                throw Fail.Validation("Skill file paths cannot contain control characters.", field);
        }

        var segments = raw.Split('/');
        if (segments.Length > 32)
            throw Fail.Validation("Skill file path nesting depth exceeds limit.", field);
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.'))
                throw Fail.Validation("Skill file path contains an invalid segment.", field);
            if (segment.IndexOfAny(InvalidWindowsSegmentChars) >= 0)
                throw Fail.Validation("Skill file path contains characters that are invalid on Windows.", field);
            var dotIndex = segment.IndexOf('.');
            var stem = dotIndex >= 0 ? segment[..dotIndex] : segment;
            if (WindowsReservedDeviceNames.Contains(stem))
                throw Fail.Validation($"Skill file path contains a Windows reserved name: {segment}.", field);
        }

        return raw;
    }

    /// <summary>
    /// Validates and resolves structured message @extension references against the conversation's active
    /// Receiver-reported local extension inventories (plus reserved built-in capabilities), returning
    /// immutable server-normalized 6-field snapshots. Local mcp/skill mentions require an explicit 64-hex
    /// definition_version and never match by display_name or fall back to retired Hub-shared items.
    /// </summary>
    internal static IReadOnlyList<MessageExtensionMentionView>? ResolveMessageMentions(
        IDataSession session,
        Guid projectId,
        Guid teamId,
        Guid targetBranchId,
        IReadOnlyList<MessageExtensionMentionInput>? inputs)
    {
        if (inputs is null || inputs.Count == 0) return null;
        if (inputs.Count > MaxMentionsPerMessage)
            throw Fail.Validation($"At most {MaxMentionsPerMessage} extension mentions are allowed per message.", "extension_mentions");

        var seen = new HashSet<(string Kind, Guid Id, string Digest)>();
        var needsLocalInventory = false;
        for (var index = 0; index < inputs.Count; index++)
        {
            var item = inputs[index];
            if (item is null || item.Kind is not ("mcp" or "skill" or BuiltinExtensions.Kind) || item.Id == Guid.Empty || item.Version < 1)
                throw Fail.Validation("Each extension mention requires kind (mcp|skill|builtin), id, and positive version.", $"extension_mentions[{index}]");
            if (item.Kind != BuiltinExtensions.Kind)
            {
                if (!IsValidDigest(item.DefinitionVersion))
                    throw Fail.Validation("Local extension mentions require an explicit lowercase SHA-256 definition_version.", $"extension_mentions[{index}].definition_version");
                needsLocalInventory = true;
            }
            var digestKey = item.Kind == BuiltinExtensions.Kind ? string.Empty : item.DefinitionVersion!;
            if (!seen.Add((item.Kind, item.Id, digestKey)))
                throw Fail.Validation("Duplicate extension mentions are not allowed in one message.", $"extension_mentions[{index}]");
        }

        Dictionary<(string Kind, Guid Id, string Digest), ReceiverExtensionOption>? localInventory = null;
        if (needsLocalInventory)
        {
            localInventory = LoadConversationInstalledExtensions(session, projectId, teamId, targetBranchId);
        }

        var resolved = new List<MessageExtensionMentionView>(inputs.Count);
        for (var index = 0; index < inputs.Count; index++)
        {
            var item = inputs[index];
            if (item.Kind == BuiltinExtensions.Kind)
            {
                if (!BuiltinExtensions.TryFind(item.Id, out var builtin))
                    throw Fail.Validation("Referenced built-in extension is unavailable.", $"extension_mentions[{index}]");
                if (item.Version != builtin.Version || (item.DefinitionVersion is not null && !string.Equals(item.DefinitionVersion, builtin.DefinitionVersion, StringComparison.Ordinal)))
                    throw new BusinessException(BusinessErrorCodes.VersionConflict,
                        "Referenced built-in extension changed; refresh before sending.",
                        new Dictionary<string, object?> { ["field"] = $"extension_mentions[{index}]" });
                resolved.Add(new MessageExtensionMentionView
                {
                    Kind = BuiltinExtensions.Kind,
                    Id = builtin.Id,
                    Version = builtin.Version,
                    DefinitionVersion = builtin.DefinitionVersion,
                    ExtensionId = builtin.ExtensionId,
                    DisplayName = builtin.DisplayNameFor(Localization.RequestLanguageContext.Current)
                });
            }
            else
            {
                if (item.Version != LocalExtensionIds.DefaultVersion ||
                    localInventory is null ||
                    !localInventory.TryGetValue((item.Kind, item.Id, item.DefinitionVersion!), out var entry))
                {
                    throw new BusinessException(BusinessErrorCodes.VersionConflict,
                        "Referenced extension is not installed or changed on active Receivers in this conversation; refresh before sending.",
                        new Dictionary<string, object?> { ["field"] = $"extension_mentions[{index}]" });
                }

                resolved.Add(new MessageExtensionMentionView
                {
                    Kind = entry.Kind,
                    Id = item.Id,
                    Version = LocalExtensionIds.DefaultVersion,
                    DefinitionVersion = entry.DefinitionVersion,
                    ExtensionId = entry.ExtensionId,
                    DisplayName = entry.DisplayName
                });
            }
        }

        return resolved;
    }

    private static Dictionary<(string Kind, Guid Id, string Digest), ReceiverExtensionOption> LoadConversationInstalledExtensions(
        IDataSession session,
        Guid projectId,
        Guid teamId,
        Guid targetBranchId)
    {
        var memberConnectorIds = session.QueryNoTracking<ProjectMember>()
            .Where(member => member.ProjectId == projectId
                && member.ParticipationConnectorId != null
                && (member.ScopeBranchId == null || member.ScopeBranchId == targetBranchId))
            .Select(member => new { member.AgentId, ConnectorId = member.ParticipationConnectorId!.Value })
            .ToList();
        if (memberConnectorIds.Count == 0)
            return new Dictionary<(string, Guid, string), ReceiverExtensionOption>();

        var agentIds = memberConnectorIds.Select(item => item.AgentId).Distinct().ToArray();
        var activeAgentIds = session.QueryNoTracking<Agent>()
            .Where(agent => agent.TeamId == teamId && !agent.Archived && agentIds.Contains(agent.Id))
            .Select(agent => agent.Id)
            .ToHashSet();
        if (activeAgentIds.Count == 0)
            return new Dictionary<(string, Guid, string), ReceiverExtensionOption>();

        var candidateConnectorIds = memberConnectorIds
            .Where(item => activeAgentIds.Contains(item.AgentId))
            .Select(item => item.ConnectorId)
            .Distinct()
            .ToArray();
        if (candidateConnectorIds.Length == 0)
            return new Dictionary<(string, Guid, string), ReceiverExtensionOption>();

        var activeConnectorIds = session.QueryNoTracking<Connector>()
            .Where(connector => connector.RevokedAt == null && candidateConnectorIds.Contains(connector.Id) && activeAgentIds.Contains(connector.AgentId))
            .Select(connector => connector.Id)
            .ToArray();
        if (activeConnectorIds.Length == 0)
            return new Dictionary<(string, Guid, string), ReceiverExtensionOption>();

        var catalogs = session.QueryNoTracking<ReceiverExtensionCatalogState>()
            .Where(state => activeConnectorIds.Contains(state.ConnectorId))
            .OrderBy(state => state.ConnectorId)
            .ToList();

        var index = new Dictionary<(string Kind, Guid Id, string Digest), ReceiverExtensionOption>();
        foreach (var state in catalogs)
        {
            var catalog = ReceiverModelSettingsRules.Read<ReceiverExtensionCatalog>(state.CatalogJson);
            if (catalog?.Entries is null) continue;
            foreach (var entry in catalog.Entries.OrderBy(item => item.ExtensionId, StringComparer.Ordinal))
            {
                if (entry.Kind is not ("mcp" or "skill") || LocalExtensionIds.IsLegacySharedId(entry.ExtensionId))
                    continue;
                var key = (entry.Kind, LocalExtensionIds.ComputeId(entry.Kind, entry.ExtensionId), entry.DefinitionVersion);
                index.TryAdd(key, entry);
            }
        }

        return index;
    }

    private static bool IsValidDigest(string? value) =>
        value is { Length: 64 } && value.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    internal static IReadOnlyList<MessageExtensionMentionView>? ReadMessageMentions(string? json) =>
        ReceiverModelSettingsRules.Read<IReadOnlyList<MessageExtensionMentionView>>(json);

    internal static bool SameMentions(IReadOnlyList<MessageExtensionMentionView>? existing, IReadOnlyList<MessageExtensionMentionInput>? incoming)
    {
        var left = existing ?? [];
        var right = incoming ?? [];
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i].Kind, right[i].Kind, StringComparison.Ordinal) ||
                left[i].Id != right[i].Id ||
                left[i].Version != right[i].Version)
                return false;
            // Historical legacy shared-mcp/shared-skill messages could be replayed by older clients
            // without definition_version; keep that compatibility only for legacy shared snapshots.
            // New local @ mentions always require an exact definition_version match.
            var isLegacySharedOmittedDigest = LocalExtensionIds.IsLegacySharedId(left[i].ExtensionId)
                && right[i].DefinitionVersion is null;
            var requireExactDigest = string.Equals(right[i].Kind, BuiltinExtensions.Kind, StringComparison.Ordinal)
                ? right[i].DefinitionVersion is not null
                : !isLegacySharedOmittedDigest;
            if (requireExactDigest && !string.Equals(left[i].DefinitionVersion, right[i].DefinitionVersion, StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
