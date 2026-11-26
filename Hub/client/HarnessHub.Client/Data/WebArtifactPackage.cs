using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using HarnessHub.Client.Data.Connection;

namespace HarnessHub.Client.Data;

/// <summary>Validation or unpacking error for a <c>.hhweb</c> (<c>harnesshub.web-artifact/1</c>) package or preview root.</summary>
public sealed class WebArtifactException(string message) : Exception(message);

/// <summary>Lightweight summary read from a verified <c>.hhweb</c> package header for the chat card.</summary>
public sealed record WebArtifactSummary(
    string ArtifactId,
    string Revision,
    string? ParentRevision,
    string Title,
    string Entry,
    int FileCount,
    long TotalBytes)
{
    public string ShortRevision => Revision.Length >= 8 ? Revision[..8] : Revision;
}

/// <summary>One validated file inside a <c>.hhweb</c> package.</summary>
public sealed record WebArtifactFileEntry(
    string RelativePath,
    long Size,
    string Sha256,
    byte[] Bytes);

/// <summary>A fully parsed and integrity-verified <c>harnesshub.web-artifact/1</c> package.</summary>
public sealed record ParsedWebArtifact(
    string ArtifactId,
    string Revision,
    string? ParentRevision,
    string Title,
    string Entry,
    IReadOnlyList<WebArtifactFileEntry> Files,
    long TotalBytes)
{
    public WebArtifactSummary Summary => new(ArtifactId, Revision, ParentRevision, Title, Entry, Files.Count, TotalBytes);
}

/// <summary>A verified preview workspace on disk inside the client's isolated temporary preview cache.</summary>
public sealed record MaterializedWebPreview(
    string RootDirectory,
    string EntryRelativePath,
    string EntryFullPath,
    string Title,
    string? Revision,
    string? ParentRevision,
    IReadOnlyList<WebPreviewSourceFile> Files);

/// <summary>
/// Validates and materializes single-file HTML attachments and <c>.hhweb</c> (<c>harnesshub.web-artifact/1</c>)
/// multi-file web artifacts into an isolated temporary preview cache. Rules match Receiver's <c>common/web-artifacts.mjs</c>
/// contract: canonical lowercase UUID, exact manifest fields, 240 UTF-16 path limit, 16-segment depth, 256 files,
/// 10 MiB wire ceiling, NFC case-folding &amp; file/directory collision checks, Windows portability, and private/credential denial.
/// Never writes into any conversation or friend workspace.
/// </summary>
public static partial class WebArtifactPackage
{
    public const string FormatId = "harnesshub.web-artifact/1";
    public const string FileExtension = ".hhweb";
    public const string MediaType = "application/vnd.harnesshub.web-artifact+json";

    /// <summary>Matches the Hub single-attachment wire ceiling (UTF-8 JSON including base64 overhead).</summary>
    public const long MaxPackageBytes = ComposerAttachmentReader.MaxBytes;

    /// <summary>Bounds the number of files unpacked from one package (aligned with Receiver WEB_ARTIFACT_MAX_FILES).</summary>
    public const int MaxFileCount = 256;

    /// <summary>Bounds single file size inside a package or single-file HTML preview.</summary>
    public const long MaxSingleFileBytes = 10L * 1024 * 1024;

    /// <summary>Matches the receiver-resources single-file read ceiling (1 MiB).</summary>
    public const long MaxRemoteSingleHtmlBytes = 1024L * 1024;

    /// <summary>Maximum POSIX path UTF-16 length and directory nesting inside an artifact.</summary>
    public const int MaxRelativePathLength = 240;
    public const int MaxSegmentLength = 255;
    public const int MaxPathDepth = 16;
    public const int MaxTitleLength = 200;

    /// <summary>Maximum UTF-8 bytes displayed directly in the source viewer to keep UI responsive.</summary>
    public const int MaxSourceViewBytes = 2 * 1024 * 1024;

    private const string VerifiedMarkerFile = ".hhweb-verified";

    private static readonly string[] RequiredManifestFields =
    [
        "format", "artifact_id", "revision", "parent_revision", "title", "entry", "files"
    ];

    private static readonly string[] RequiredFileFields =
    [
        "path", "size", "sha256", "content_base64"
    ];

    /// <summary>Private, tool-state, credential, and reserved names denied identically to Receiver common/web-artifacts.mjs.</summary>
    private static readonly HashSet<string> PrivateParts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".harness", ".git", ".hg", ".svn", ".ssh", ".gnupg", ".aws", ".agent", ".agents", ".codex", ".claude",
        ".config", ".cursor", "connector-state", ".npmrc", ".netrc", ".pypirc", ".git-credentials",
        "access-token", "token.env", "auth.json", "credentials", "credentials.json", "id_rsa", "id_ed25519",
        VerifiedMarkerFile
    };

    private static readonly HashSet<string> CredentialExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pem", ".key", ".p12", ".pfx", ".kdbx", ".jks"
    };

    /// <summary>Test seam: overrides the isolated preview cache root (otherwise uses <see cref="ClientDataPaths"/>).</summary>
    internal static string? PreviewCacheRootOverride { get; set; }

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex LowercaseUuidPattern();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256HexPattern();

    [GeneratedRegex("^\\.hhweb-publish-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\\.hhweb$", RegexOptions.CultureInvariant)]
    private static partial Regex StagingPackageNamePattern();

    [GeneratedRegex("^(?:con|prn|aux|nul|conin\\$|conout\\$|com[1-9\u00B9\u00B2\u00B3]|lpt[1-9\u00B9\u00B2\u00B3])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedWindowsNamePattern();

    public static bool IsHtmlAttachment(string? name, string? mediaType)
    {
        if (IsWebArtifactAttachment(name, mediaType)) return false;
        if (!string.IsNullOrWhiteSpace(mediaType))
        {
            var normalized = mediaType.Split(';', 2)[0].Trim();
            if (normalized.Equals("text/html", StringComparison.OrdinalIgnoreCase)) return true;
        }

        return HasHtmlExtension(name);
    }

    public static bool IsWebArtifactAttachment(string? name, string? mediaType)
    {
        if (!string.IsNullOrWhiteSpace(name)
            && Path.GetExtension(name).Equals(FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(mediaType))
        {
            var normalized = mediaType.Split(';', 2)[0].Trim();
            if (normalized.Equals(MediaType, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasHtmlExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var extension = Path.GetExtension(path);
        return extension.Equals(".html", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true only for a complete standalone HTML webpage document (e.g. <c>&lt;!doctype html&gt;</c>
    /// or paired <c>&lt;html&gt;...&lt;/html&gt;</c>) within the 1 MiB inline cap, never for ordinary HTML fragments.
    /// </summary>
    public static bool IsCompleteHtmlDocument(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        if (Encoding.UTF8.GetByteCount(source) > MaxRemoteSingleHtmlBytes) return false;
        var trimmed = source.AsSpan().TrimStart("\uFEFF \t\r\n".AsSpan());
        if (trimmed.IsEmpty) return false;

        var hasDoctype = trimmed.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase);
        var hasHtmlOpen = ContainsHtmlTagStart(trimmed, "<html");
        var hasHtmlClose = trimmed.IndexOf("</html", StringComparison.OrdinalIgnoreCase) >= 0;
        var hasBodyOrHead = ContainsHtmlTagStart(trimmed, "<body") || ContainsHtmlTagStart(trimmed, "<head");

        if (hasDoctype)
        {
            return hasHtmlOpen || hasBodyOrHead;
        }

        return hasHtmlOpen && hasHtmlClose;
    }

    private static bool ContainsHtmlTagStart(ReadOnlySpan<char> text, string tagPrefix)
    {
        var search = text;
        while (!search.IsEmpty)
        {
            var idx = search.IndexOf(tagPrefix.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;
            var after = idx + tagPrefix.Length;
            if (after < search.Length && (search[after] is '>' or '/' || char.IsWhiteSpace(search[after])))
            {
                return true;
            }

            search = search[(idx + 1)..];
        }

        return false;
    }

    /// <summary>Isolated preview cache root inside the client's local cache directory.</summary>
    public static string ResolvePreviewCacheRoot() =>
        !string.IsNullOrWhiteSpace(PreviewCacheRootOverride)
            ? PreviewCacheRootOverride!
            : Path.Combine(ClientDataPaths.ResolveDirectory(), "cache", "web-preview");

    /// <summary>Computes the canonical <c>HHWEB1</c> revision digest per the HarnessHub web-artifact/1 contract.</summary>
    public static string ComputeRevision(
        string artifactId,
        string? parentRevision,
        string entry,
        IEnumerable<(string Path, long Size, string Sha256)> files)
    {
        var builder = new StringBuilder();
        builder.Append("HHWEB1\n");
        builder.Append(artifactId).Append('\n');
        builder.Append(parentRevision ?? string.Empty).Append('\n');
        builder.Append(entry).Append('\n');
        foreach (var (path, size, sha256) in files)
        {
            builder.Append(path).Append('\t').Append(size).Append('\t').Append(sha256).Append('\n');
        }

        var bytes = Encoding.UTF8.GetBytes(builder.ToString());
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    /// <summary>Whether a single path segment is a denied private, credential, env, or temporary staging entry.</summary>
    public static bool IsPrivateOrCredentialSegment(string segment)
    {
        var lower = segment.ToLowerInvariant();
        if (PrivateParts.Contains(lower)
            || lower == ".env"
            || lower == ".envrc"
            || lower.StartsWith(".env.", StringComparison.Ordinal)
            || StagingPackageNamePattern().IsMatch(lower))
        {
            return true;
        }

        var ext = Path.GetExtension(lower);
        return ext.Length > 0 && CredentialExtensions.Contains(ext);
    }

    /// <summary>Validates a relative POSIX path inside an artifact or verified preview directory.</summary>
    public static string ValidateRelativePath(string? relativePath, bool requireHtmlExtension = false)
    {
        if (string.IsNullOrEmpty(relativePath))
        {
            throw new WebArtifactException("作品内文件路径不能为空");
        }

        if (relativePath.Length > MaxRelativePathLength)
        {
            throw new WebArtifactException($"作品内路径过长（超过 {MaxRelativePathLength} 字符）");
        }

        if (!IsWellFormedUtf16(relativePath))
        {
            throw new WebArtifactException("作品内路径包含无效 Unicode 字符");
        }

        if (relativePath.StartsWith('/') || relativePath.EndsWith('/') || relativePath.Contains("//", StringComparison.Ordinal))
        {
            throw new WebArtifactException($"作品内路径不允许绝对路径或空目录段：{relativePath}");
        }

        var segments = relativePath.Split('/');
        if (segments.Length > MaxPathDepth)
        {
            throw new WebArtifactException($"作品目录层级过深（超过 {MaxPathDepth} 层）：{relativePath}");
        }

        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment.Length > MaxSegmentLength || segment is "." or "..")
            {
                throw new WebArtifactException($"作品内路径不允许空段、超长段或目录穿越：{relativePath}");
            }

            if (ContainsForbiddenPathCharacter(segment))
            {
                throw new WebArtifactException($"作品内路径包含非法或不可移植字符：{relativePath}");
            }

            if (segment.EndsWith(' ') || segment.EndsWith('.'))
            {
                throw new WebArtifactException($"作品内路径不允许以点或空格结尾：{relativePath}");
            }

            if (IsReservedWindowsSegment(segment))
            {
                throw new WebArtifactException($"作品内路径包含 Windows 保留名称：{relativePath}");
            }

            if (IsPrivateOrCredentialSegment(segment))
            {
                throw new WebArtifactException($"作品内路径包含受保护的私有或凭据项 {segment}：{relativePath}");
            }
        }

        if (requireHtmlExtension && !HasHtmlExtension(relativePath))
        {
            throw new WebArtifactException($"作品入口必须是 .html 或 .htm 文件：{relativePath}");
        }

        return relativePath;
    }

    /// <summary>Parses and strictly verifies a <c>.hhweb</c> UTF-8 JSON file on disk.</summary>
    public static ParsedWebArtifact ParseFile(string packagePath, long? maxArtifactBytes = null)
    {
        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
        {
            throw new WebArtifactException("找不到网页作品文件");
        }

        var limit = ResolveByteLimit(maxArtifactBytes);
        EnsureNoReparsePoint(packagePath);
        var info = new FileInfo(packagePath);
        if (info.Length <= 0)
        {
            throw new WebArtifactException("网页作品文件为空");
        }

        if (info.Length > limit)
        {
            throw new WebArtifactException($"网页作品超过 {ComposerAttachmentReader.FormatSize(limit)} 单附件上限");
        }

        var raw = File.ReadAllBytes(packagePath);
        return ParseBytes(raw, maxArtifactBytes: limit);
    }

    /// <summary>Parses and strictly verifies <c>.hhweb</c> UTF-8 JSON bytes.</summary>
    public static ParsedWebArtifact ParseBytes(ReadOnlySpan<byte> utf8Bytes, string? fallbackTitle = null, long? maxArtifactBytes = null)
    {
        var limit = ResolveByteLimit(maxArtifactBytes);
        if (utf8Bytes.Length == 0)
        {
            throw new WebArtifactException("网页作品内容为空");
        }

        if (utf8Bytes.Length > limit)
        {
            throw new WebArtifactException($"网页作品超过 {ComposerAttachmentReader.FormatSize(limit)} 单附件上限");
        }

        // Strict UTF-8 validation matching Receiver TextDecoder('utf-8', { fatal: true }).
        string jsonText;
        try
        {
            jsonText = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(utf8Bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new WebArtifactException("网页作品不是有效的 UTF-8 编码");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(jsonText, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            });
        }
        catch (JsonException)
        {
            throw new WebArtifactException("网页作品 JSON 格式无效");
        }

        using (document)
        {
            var root = document.RootElement;
            if (!HasExactProperties(root, RequiredManifestFields))
            {
                throw new WebArtifactException("网页作品清单字段不完整或包含未定义字段");
            }

            var format = RequireString(root, "format");
            if (!string.Equals(format, FormatId, StringComparison.Ordinal))
            {
                throw new WebArtifactException($"不支持的网页作品格式：{format}");
            }

            var artifactId = RequireString(root, "artifact_id");
            if (!LowercaseUuidPattern().IsMatch(artifactId))
            {
                throw new WebArtifactException("网页作品 artifact_id 必须是规范小写 UUID");
            }

            var revision = RequireString(root, "revision");
            if (!Sha256HexPattern().IsMatch(revision))
            {
                throw new WebArtifactException("网页作品 revision 不是有效的小写 SHA-256");
            }

            string? parentRevision = null;
            if (root.TryGetProperty("parent_revision", out var parentProperty) && parentProperty.ValueKind != JsonValueKind.Null)
            {
                if (parentProperty.ValueKind != JsonValueKind.String)
                {
                    throw new WebArtifactException("网页作品 parent_revision 必须是字符串或 null");
                }

                parentRevision = parentProperty.GetString();
                if (string.IsNullOrEmpty(parentRevision) || !Sha256HexPattern().IsMatch(parentRevision))
                {
                    throw new WebArtifactException("网页作品 parent_revision 不是有效的小写 SHA-256");
                }
            }

            var rawTitle = RequireString(root, "title");
            var title = ValidateManifestTitle(rawTitle);

            var entry = ValidateRelativePath(RequireString(root, "entry"), requireHtmlExtension: true);

            var filesElement = root.GetProperty("files");
            if (filesElement.ValueKind != JsonValueKind.Array)
            {
                throw new WebArtifactException("网页作品缺少 files 列表");
            }

            var fileCount = filesElement.GetArrayLength();
            if (fileCount == 0)
            {
                throw new WebArtifactException("网页作品不包含任何文件");
            }

            if (fileCount > MaxFileCount)
            {
                throw new WebArtifactException($"网页作品文件数过多（{fileCount} > {MaxFileCount}）");
            }

            var rawDecodedLimit = (limit * 3) / 4;
            var entries = new List<WebArtifactFileEntry>(fileCount);
            var tree = new Dictionary<string, (string Path, bool IsFile)>(StringComparer.Ordinal);
            string? previousPath = null;
            var hasEntry = false;
            long totalDecoded = 0;

            foreach (var item in filesElement.EnumerateArray())
            {
                if (!HasExactProperties(item, RequiredFileFields))
                {
                    throw new WebArtifactException("网页作品文件项字段不完整或包含未定义字段");
                }

                var relativePath = ValidateRelativePath(RequireString(item, "path"));
                if (previousPath is not null)
                {
                    var cmp = string.CompareOrdinal(previousPath, relativePath);
                    if (cmp == 0)
                    {
                        throw new WebArtifactException($"网页作品存在重复路径：{relativePath}");
                    }

                    if (cmp > 0)
                    {
                        throw new WebArtifactException($"网页作品文件列表未按路径字典序排列：{relativePath}");
                    }
                }

                previousPath = relativePath;
                AddTreePath(tree, relativePath);

                var sizeProp = item.GetProperty("size");
                if (sizeProp.ValueKind != JsonValueKind.Number || !sizeProp.TryGetInt64(out var declaredSize) || declaredSize < 0)
                {
                    throw new WebArtifactException($"作品文件 size 无效：{relativePath}");
                }

                if (declaredSize > rawDecodedLimit)
                {
                    throw new WebArtifactException($"作品内单文件超过上限：{relativePath}");
                }

                var declaredSha = RequireString(item, "sha256");
                if (!Sha256HexPattern().IsMatch(declaredSha))
                {
                    throw new WebArtifactException($"作品文件 sha256 格式无效：{relativePath}");
                }

                var base64 = RequireString(item, "content_base64", allowEmpty: true);
                var expectedBase64Len = ((declaredSize + 2) / 3) * 4;
                if (base64.Length != expectedBase64Len)
                {
                    throw new WebArtifactException($"作品文件 base64 编码长度不规范：{relativePath}");
                }

                byte[] decoded;
                try
                {
                    decoded = base64.Length == 0 ? [] : Convert.FromBase64String(base64);
                }
                catch (FormatException)
                {
                    throw new WebArtifactException($"作品文件 content_base64 解码失败：{relativePath}");
                }

                if (decoded.LongLength != declaredSize || !string.Equals(Convert.ToBase64String(decoded), base64, StringComparison.Ordinal))
                {
                    throw new WebArtifactException($"作品文件长度或 base64 编码不匹配：{relativePath}");
                }

                totalDecoded += decoded.LongLength;
                if (totalDecoded > rawDecodedLimit)
                {
                    throw new WebArtifactException($"网页作品解包总大小超过 {ComposerAttachmentReader.FormatSize(limit)} 限制");
                }

                var actualSha = Convert.ToHexStringLower(SHA256.HashData(decoded));
                if (!string.Equals(actualSha, declaredSha, StringComparison.Ordinal))
                {
                    throw new WebArtifactException($"作品文件 SHA-256 校验失败：{relativePath}");
                }

                if (string.Equals(relativePath, entry, StringComparison.Ordinal))
                {
                    hasEntry = true;
                }

                entries.Add(new WebArtifactFileEntry(relativePath, declaredSize, declaredSha, decoded));
            }

            if (!hasEntry)
            {
                throw new WebArtifactException($"作品入口文件不在 files 列表中：{entry}");
            }

            var computedRevision = ComputeRevision(
                artifactId,
                parentRevision,
                entry,
                entries.Select(f => (f.RelativePath, f.Size, f.Sha256)));
            if (!string.Equals(computedRevision, revision, StringComparison.Ordinal))
            {
                throw new WebArtifactException("网页作品 revision 完整性校验失败");
            }

            return new ParsedWebArtifact(artifactId, revision, parentRevision, title, entry, entries, totalDecoded);
        }
    }

    /// <summary>Tries to read a verified summary from an already-local <c>.hhweb</c> file without throwing.</summary>
    public static WebArtifactSummary? TryReadSummary(string packagePath)
    {
        try
        {
            return ParseFile(packagePath).Summary;
        }
        catch (Exception exception) when (exception is WebArtifactException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Unpacks a verified <c>.hhweb</c> artifact into the client's isolated temporary preview cache (keyed by revision)
    /// and returns the verified directory and entry path. Never touches any conversation workspace.
    /// </summary>
    public static MaterializedWebPreview MaterializeArtifact(ParsedWebArtifact artifact)
    {
        var cacheRoot = Path.GetFullPath(Path.Combine(ResolvePreviewCacheRoot(), "artifacts"));
        Directory.CreateDirectory(cacheRoot);
        EnsureNoReparsePoint(cacheRoot);

        var finalDirectory = Path.GetFullPath(Path.Combine(cacheRoot, artifact.Revision));
        if (Directory.Exists(finalDirectory) && IsVerifiedDirectory(finalDirectory, artifact.Revision, artifact.Entry))
        {
            return BuildMaterializedResult(finalDirectory, artifact);
        }

        var stagingDirectory = Path.GetFullPath(Path.Combine(cacheRoot, $"{artifact.Revision}.staging.{Guid.NewGuid():N}"));
        try
        {
            Directory.CreateDirectory(stagingDirectory);
            WriteFilesContained(stagingDirectory, artifact.Files);
            File.WriteAllText(Path.Combine(stagingDirectory, VerifiedMarkerFile), artifact.Revision, Encoding.UTF8);

            try
            {
                if (Directory.Exists(finalDirectory))
                {
                    if (IsVerifiedDirectory(finalDirectory, artifact.Revision, artifact.Entry))
                    {
                        return BuildMaterializedResult(finalDirectory, artifact);
                    }

                    Directory.Delete(finalDirectory, recursive: true);
                }

                Directory.Move(stagingDirectory, finalDirectory);
            }
            catch (IOException) when (Directory.Exists(finalDirectory) && IsVerifiedDirectory(finalDirectory, artifact.Revision, artifact.Entry))
            {
                // Another window materialized the exact same content-addressed revision concurrently.
            }

            return BuildMaterializedResult(finalDirectory, artifact);
        }
        finally
        {
            if (Directory.Exists(stagingDirectory))
            {
                try { Directory.Delete(stagingDirectory, recursive: true); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>
    /// Isolates a single local HTML file into its own temporary preview subdirectory so the preview virtual host
    /// never exposes sibling attachment cache files.
    /// </summary>
    public static MaterializedWebPreview MaterializeSingleHtml(string sourcePath, string displayName)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
        {
            throw new WebArtifactException("找不到 HTML 文件");
        }

        EnsureNoReparsePoint(sourcePath);
        var info = new FileInfo(sourcePath);
        if (info.Length <= 0)
        {
            throw new WebArtifactException("HTML 文件为空");
        }

        if (info.Length > MaxSingleFileBytes)
        {
            throw new WebArtifactException($"HTML 文件超过 {ComposerAttachmentReader.FormatSize(MaxSingleFileBytes)} 上限");
        }

        var bytes = File.ReadAllBytes(sourcePath);
        return MaterializeSingleHtmlBytes(bytes, displayName);
    }

    /// <summary>
    /// Isolates single HTML document bytes into a content-addressed temporary preview subdirectory under
    /// <c>cache/web-preview/single/&lt;sha&gt;/</c> so the preview virtual host never exposes sibling files.
    /// </summary>
    public static MaterializedWebPreview MaterializeSingleHtmlBytes(byte[] bytes, string displayName)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0)
        {
            throw new WebArtifactException("HTML 文件为空");
        }

        if (bytes.LongLength > MaxSingleFileBytes)
        {
            throw new WebArtifactException($"HTML 文件超过 {ComposerAttachmentReader.FormatSize(MaxSingleFileBytes)} 上限");
        }

        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var safeFileName = SafeSingleHtmlFileName(displayName);
        var cacheRoot = Path.GetFullPath(Path.Combine(ResolvePreviewCacheRoot(), "single"));
        Directory.CreateDirectory(cacheRoot);
        EnsureNoReparsePoint(cacheRoot);

        var finalDirectory = Path.GetFullPath(Path.Combine(cacheRoot, sha));
        var entryFullPath = ResolveContainedPath(finalDirectory, safeFileName);
        if (!File.Exists(entryFullPath) || new FileInfo(entryFullPath).Length != bytes.LongLength)
        {
            var stagingDirectory = Path.GetFullPath(Path.Combine(cacheRoot, $"{sha}.staging.{Guid.NewGuid():N}"));
            try
            {
                Directory.CreateDirectory(stagingDirectory);
                File.WriteAllBytes(ResolveContainedPath(stagingDirectory, safeFileName), bytes);
                try
                {
                    if (!Directory.Exists(finalDirectory))
                    {
                        Directory.Move(stagingDirectory, finalDirectory);
                    }
                    else if (!File.Exists(entryFullPath))
                    {
                        File.Copy(ResolveContainedPath(stagingDirectory, safeFileName), entryFullPath, overwrite: false);
                    }
                }
                catch (IOException) when (File.Exists(entryFullPath))
                {
                }
            }
            finally
            {
                if (Directory.Exists(stagingDirectory))
                {
                    try { Directory.Delete(stagingDirectory, recursive: true); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        EnsureNoReparsePointChain(finalDirectory, entryFullPath);
        var title = TryExtractHtmlTitle(bytes) ?? SanitizeTitle(Path.GetFileNameWithoutExtension(displayName), displayName);
        var files = new[] { new WebPreviewSourceFile(safeFileName, entryFullPath, bytes.LongLength, sha) };
        return new MaterializedWebPreview(finalDirectory, safeFileName, entryFullPath, title, null, null, files);
    }

    /// <summary>
    /// Isolates authorized single-file HTML bytes into a dedicated per-preview temporary directory under
    /// <c>cache/web-preview/transient/&lt;id&gt;/</c> so the preview virtual host exposes ONLY that single file
    /// (no sibling files, no workspace access) and the window deletes the folder immediately on close.
    /// </summary>
    public static MaterializedWebPreview MaterializeTransientHtmlBytes(
        byte[] bytes,
        string displayName,
        long maxBytes = MaxRemoteSingleHtmlBytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var limit = maxBytes < 1 ? MaxRemoteSingleHtmlBytes : Math.Min(MaxSingleFileBytes, maxBytes);
        if (bytes.LongLength > limit)
        {
            throw new WebArtifactException($"HTML 文件超过 {ComposerAttachmentReader.FormatSize(limit)} 上限");
        }

        var safeFileName = SafeSingleHtmlFileName(displayName);
        var transientRoot = Path.GetFullPath(Path.Combine(ResolvePreviewCacheRoot(), "transient"));
        Directory.CreateDirectory(transientRoot);
        EnsureNoReparsePoint(transientRoot);

        var instanceDirectory = Path.GetFullPath(Path.Combine(transientRoot, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(instanceDirectory);
        try
        {
            var entryFullPath = ResolveContainedPath(instanceDirectory, safeFileName);
            File.WriteAllBytes(entryFullPath, bytes);
            EnsureNoReparsePointChain(instanceDirectory, entryFullPath);

            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var title = TryExtractHtmlTitle(bytes) ?? SanitizeTitle(Path.GetFileNameWithoutExtension(displayName), displayName);
            var files = new[] { new WebPreviewSourceFile(safeFileName, entryFullPath, bytes.LongLength, sha) };
            return new MaterializedWebPreview(instanceDirectory, safeFileName, entryFullPath, title, null, null, files);
        }
        catch
        {
            TryDeleteTransientDirectory(instanceDirectory);
            throw;
        }
    }

    /// <summary>
    /// Deletes a per-preview transient directory created by <see cref="MaterializeTransientHtmlBytes"/>,
    /// refusing to touch anything outside <c>cache/web-preview/transient/</c>.
    /// </summary>
    public static void TryDeleteTransientDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        try
        {
            var transientRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(ResolvePreviewCacheRoot(), "transient")));
            var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var prefix = transientRoot + Path.DirectorySeparatorChar;
            if (!fullDir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(fullDir))
            {
                return;
            }

            EnsureNoReparsePoint(fullDir);
            Directory.Delete(fullDir, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or WebArtifactException)
        {
            // If WebView2 is still releasing a handle immediately after Dispose, retry briefly asynchronously.
            var retryDir = directory;
            var capturedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(ResolvePreviewCacheRoot(), "transient")));
            _ = Task.Run(async () =>
            {
                foreach (var delayMs in new[] { 150, 300, 500, 800 })
                {
                    await Task.Delay(delayMs).ConfigureAwait(false);
                    try
                    {
                        var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(retryDir));
                        if (!fullDir.StartsWith(capturedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                            || !Directory.Exists(fullDir))
                        {
                            return;
                        }

                        if ((File.GetAttributes(fullDir) & FileAttributes.ReparsePoint) == 0)
                        {
                            Directory.Delete(fullDir, recursive: true);
                            return;
                        }
                    }
                    catch (Exception retryException) when (retryException is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            });
        }
    }

    /// <summary>
    /// Validates an already-materialized artifact directory and relative entry path (reusable entry for
    /// versioned web-artifact contracts and Receiver-synced directories).
    /// </summary>
    public static MaterializedWebPreview ValidateExistingDirectory(
        string rootDirectory,
        string relativeEntryPath,
        string? title = null,
        string? revision = null,
        string? parentRevision = null)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
        {
            throw new WebArtifactException("作品目录不存在");
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        EnsureNoReparsePoint(fullRoot);

        var entry = ValidateRelativePath(relativeEntryPath, requireHtmlExtension: true);
        var entryFullPath = ResolveContainedPath(fullRoot, entry);
        if (!File.Exists(entryFullPath))
        {
            throw new WebArtifactException($"找不到作品入口文件：{entry}");
        }

        EnsureNoReparsePointChain(fullRoot, entryFullPath);

        var maxDecoded = (MaxPackageBytes * 3) / 4;
        var files = new List<WebPreviewSourceFile>();
        var tree = new Dictionary<string, (string Path, bool IsFile)>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        pending.Push(fullRoot);
        long totalBytes = 0;

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var entryInfo in new DirectoryInfo(current).EnumerateFileSystemInfos())
            {
                if ((entryInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new WebArtifactException($"作品目录包含符号链接，已拒绝预览：{entryInfo.Name}");
                }

                if (entryInfo.Name.Equals(VerifiedMarkerFile, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(current, fullRoot, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (entryInfo is DirectoryInfo dir)
                {
                    if (IsPrivateOrCredentialSegment(dir.Name))
                    {
                        throw new WebArtifactException($"作品目录包含受保护目录，已拒绝预览：{dir.Name}");
                    }

                    pending.Push(dir.FullName);
                }
                else if (entryInfo is FileInfo file)
                {
                    if (files.Count >= MaxFileCount)
                    {
                        throw new WebArtifactException($"作品目录文件数超过上限（{MaxFileCount}）");
                    }

                    var relative = Path.GetRelativePath(fullRoot, file.FullName).Replace('\\', '/');
                    ValidateRelativePath(relative);
                    AddTreePath(tree, relative);
                    totalBytes += file.Length;
                    if (totalBytes > maxDecoded)
                    {
                        throw new WebArtifactException($"作品目录总大小超过 {ComposerAttachmentReader.FormatSize(MaxPackageBytes)} 限制");
                    }

                    files.Add(new WebPreviewSourceFile(relative, file.FullName, file.Length));
                }
            }
        }

        files.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        var resolvedTitle = SanitizeTitle(title, TryExtractHtmlTitleFromFile(entryFullPath) ?? Path.GetFileName(entry));
        return new MaterializedWebPreview(fullRoot, entry, entryFullPath, resolvedTitle, revision, parentRevision, files);
    }

    /// <summary>Exports a verified <c>.hhweb</c> artifact into a user-chosen destination folder.</summary>
    public static string ExportArtifactToFolder(ParsedWebArtifact artifact, string parentDirectory)
    {
        if (string.IsNullOrWhiteSpace(parentDirectory) || WorkspaceIndex.IsPrivatePath(parentDirectory))
        {
            throw new WebArtifactException("无效的保存目录");
        }

        var folderBaseName = SanitizeFolderName(artifact.Title, $"web-artifact-{artifact.Summary.ShortRevision}");
        var destination = UniqueSubdirectory(parentDirectory, folderBaseName);
        Directory.CreateDirectory(destination);
        WriteFilesContained(destination, artifact.Files);
        return destination;
    }

    /// <summary>Exports a verified directory's files into a user-chosen destination folder.</summary>
    public static string ExportDirectoryToFolder(MaterializedWebPreview preview, string parentDirectory)
    {
        if (string.IsNullOrWhiteSpace(parentDirectory) || WorkspaceIndex.IsPrivatePath(parentDirectory))
        {
            throw new WebArtifactException("无效的保存目录");
        }

        var folderBaseName = SanitizeFolderName(preview.Title, "web-artifact");
        var destination = UniqueSubdirectory(parentDirectory, folderBaseName);
        Directory.CreateDirectory(destination);
        foreach (var file in preview.Files)
        {
            ValidateRelativePath(file.RelativePath);
            EnsureNoReparsePointChain(preview.RootDirectory, file.FullPath);
            var target = ResolveContainedPath(destination, file.RelativePath);
            var targetDir = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(targetDir);
            File.Copy(file.FullPath, target, overwrite: false);
        }

        return destination;
    }

    /// <summary>Safely extracts the static HTML <c>&lt;title&gt;</c> without executing any script or loading external resources.</summary>
    public static string? TryExtractHtmlTitleFromFile(string fullPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath)) return null;
            EnsureNoReparsePoint(fullPath);
            var info = new FileInfo(fullPath);
            if (info.Length == 0 || info.Length > MaxSingleFileBytes) return null;
            var readCount = (int)Math.Min(info.Length, 64 * 1024);
            var buffer = new byte[readCount];
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var actual = stream.Read(buffer, 0, readCount);
            return actual > 0 ? TryExtractHtmlTitle(buffer.AsSpan(0, actual)) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or WebArtifactException)
        {
            return null;
        }
    }

    public static string? TryExtractHtmlTitle(ReadOnlySpan<byte> htmlBytes)
    {
        if (htmlBytes.Length == 0) return null;
        var text = DecodeUtf8Lossy(htmlBytes).TrimStart('\uFEFF');
        try
        {
            var parser = new HtmlParser(new HtmlParserOptions { IsScripting = false });
            using var document = parser.ParseDocument(text);
            var title = !string.IsNullOrWhiteSpace(document.Title)
                ? document.Title
                : document.Head?.Children.FirstOrDefault(e => e.LocalName.Equals("title", StringComparison.OrdinalIgnoreCase))?.TextContent;
            return string.IsNullOrWhiteSpace(title) ? null : SanitizeTitle(title, string.Empty);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Reads a text source file for display in the source viewer; returns null text with a reason for binary or oversized files.</summary>
    public static (string? Text, string? Notice) ReadSourceForDisplay(string fullPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
            {
                return (null, "找不到该文件");
            }

            EnsureNoReparsePoint(fullPath);
            var info = new FileInfo(fullPath);
            if (info.Length > MaxSourceViewBytes)
            {
                return (null, $"文件较大（{ComposerAttachmentReader.FormatSize(info.Length)}），超出源码预览上限，请另存后用编辑器查看。");
            }

            var bytes = File.ReadAllBytes(fullPath);
            string text;
            try
            {
                text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return (null, $"此文件为二进制或非 UTF-8 编码（{ComposerAttachmentReader.FormatSize(bytes.LongLength)}），请另存后查看。");
            }

            if (text.Any(ch => char.IsControl(ch) && ch is not '\r' and not '\n' and not '\t'))
            {
                return (null, $"此文件为二进制内容（{ComposerAttachmentReader.FormatSize(bytes.LongLength)}），请另存后查看。");
            }

            return (text.TrimStart('\uFEFF'), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or WebArtifactException)
        {
            return (null, $"无法读取文件源码：{exception.Message}");
        }
    }

    internal static string ResolveContainedPath(string rootDirectory, string relativePosixPath)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        var combined = Path.GetFullPath(Path.Combine(fullRoot, relativePosixPath.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = fullRoot + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new WebArtifactException($"路径超出作品目录边界：{relativePosixPath}");
        }

        return combined;
    }

    private static long ResolveByteLimit(long? requested)
    {
        if (requested is null) return MaxPackageBytes;
        if (requested.Value < 1) throw new WebArtifactException("网页作品大小上限无效");
        return Math.Min(MaxPackageBytes, requested.Value);
    }

    /// <summary>Rejects file/directory, case-folding, and NFC Unicode normalization collisions across all prefixes.</summary>
    private static void AddTreePath(Dictionary<string, (string Path, bool IsFile)> tree, string relativePath)
    {
        var parts = relativePath.Split('/');
        for (var i = 1; i <= parts.Length; i++)
        {
            var prefix = string.Join('/', parts, 0, i);
            var key = prefix.Normalize(NormalizationForm.FormC).ToLowerInvariant();
            var isFile = i == parts.Length;
            if (tree.TryGetValue(key, out var existing))
            {
                if (!string.Equals(existing.Path, prefix, StringComparison.Ordinal) || existing.IsFile || isFile)
                {
                    throw new WebArtifactException($"网页作品含有冲突或重复路径：{relativePath}");
                }
            }
            else
            {
                tree[key] = (prefix, isFile);
            }
        }
    }

    private static bool HasExactProperties(JsonElement element, string[] expected)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var count = 0;
        foreach (var _ in element.EnumerateObject()) count++;
        if (count != expected.Length) return false;
        foreach (var name in expected)
        {
            if (!element.TryGetProperty(name, out _)) return false;
        }

        return true;
    }

    private static string ValidateManifestTitle(string value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > MaxTitleLength
            || !IsWellFormedUtf16(value)
            || value.Any(char.IsControl)
            || !string.Equals(value.Trim(), value, StringComparison.Ordinal))
        {
            throw new WebArtifactException("网页作品 title 必须是 1–200 字符且不含控制字符或首尾空白");
        }

        return value;
    }

    private static bool IsWellFormedUtf16(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) return false;
                i++;
            }
            else if (char.IsLowSurrogate(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsForbiddenPathCharacter(string segment)
    {
        foreach (var ch in segment)
        {
            if (char.IsControl(ch) || ch is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsReservedWindowsSegment(string segment)
    {
        var dot = segment.IndexOf('.');
        var stem = (dot >= 0 ? segment[..dot] : segment).TrimEnd();
        return ReservedWindowsNamePattern().IsMatch(stem);
    }

    private static MaterializedWebPreview BuildMaterializedResult(string rootDirectory, ParsedWebArtifact artifact)
    {
        var entryFull = ResolveContainedPath(rootDirectory, artifact.Entry);
        EnsureNoReparsePointChain(rootDirectory, entryFull);
        var files = artifact.Files
            .Select(f => new WebPreviewSourceFile(f.RelativePath, ResolveContainedPath(rootDirectory, f.RelativePath), f.Size, f.Sha256))
            .ToArray();
        return new MaterializedWebPreview(rootDirectory, artifact.Entry, entryFull, artifact.Title, artifact.Revision, artifact.ParentRevision, files);
    }

    private static bool IsVerifiedDirectory(string rootDirectory, string expectedRevision, string entry)
    {
        try
        {
            EnsureNoReparsePoint(rootDirectory);
            var markerPath = Path.Combine(rootDirectory, VerifiedMarkerFile);
            if (!File.Exists(markerPath)) return false;
            EnsureNoReparsePoint(markerPath);
            var recorded = File.ReadAllText(markerPath, Encoding.UTF8).Trim();
            if (!string.Equals(recorded, expectedRevision, StringComparison.Ordinal)) return false;
            var entryPath = ResolveContainedPath(rootDirectory, entry);
            if (!File.Exists(entryPath)) return false;
            EnsureNoReparsePointChain(rootDirectory, entryPath);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or WebArtifactException)
        {
            return false;
        }
    }

    private static void WriteFilesContained(string rootDirectory, IReadOnlyList<WebArtifactFileEntry> files)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        EnsureNoReparsePoint(fullRoot);
        foreach (var file in files)
        {
            var destination = ResolveContainedPath(fullRoot, file.RelativePath);
            var directory = Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(directory);
            EnsureNoReparsePointChain(fullRoot, directory);
            File.WriteAllBytes(destination, file.Bytes);
        }
    }

    private static void EnsureNoReparsePoint(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new WebArtifactException("检测到符号链接，已拒绝访问");
        }
    }

    private static void EnsureNoReparsePointChain(string rootDirectory, string targetPath)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
        EnsureNoReparsePoint(fullRoot);
        while (!string.Equals(current, fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            EnsureNoReparsePoint(current);
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                throw new WebArtifactException("路径脱离作品目录");
            }

            current = Path.TrimEndingDirectorySeparator(parent);
        }
    }

    private static string RequireString(JsonElement parent, string propertyName, bool allowEmpty = false)
    {
        if (!parent.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            throw new WebArtifactException($"网页作品缺少字符串字段 {propertyName}");
        }

        var value = prop.GetString() ?? string.Empty;
        if (!allowEmpty && string.IsNullOrWhiteSpace(value))
        {
            throw new WebArtifactException($"网页作品字段 {propertyName} 不能为空");
        }

        return value;
    }

    private static string SanitizeTitle(string? raw, string fallback)
    {
        var source = string.IsNullOrWhiteSpace(raw) ? fallback : raw;
        var cleaned = new string(source.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (cleaned.Length == 0) cleaned = fallback;
        return cleaned.Length <= MaxTitleLength ? cleaned : cleaned[..MaxTitleLength];
    }

    private static string SafeSingleHtmlFileName(string displayName)
    {
        var name = Path.GetFileName(displayName ?? string.Empty);
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Where(ch => !char.IsControl(ch) && Array.IndexOf(invalid, ch) < 0).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(cleaned) || !HasHtmlExtension(cleaned) || IsReservedWindowsSegment(cleaned) || IsPrivateOrCredentialSegment(cleaned))
        {
            cleaned = "index.html";
        }

        return cleaned;
    }

    private static string SanitizeFolderName(string? title, string fallback)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var source = string.IsNullOrWhiteSpace(title) ? fallback : title;
        var cleaned = new string(source.Select(ch => char.IsControl(ch) || Array.IndexOf(invalid, ch) >= 0 ? '_' : ch).ToArray()).Trim(' ', '.');
        if (cleaned.Length == 0 || IsReservedWindowsSegment(cleaned) || IsPrivateOrCredentialSegment(cleaned))
        {
            cleaned = fallback;
        }

        return cleaned.Length <= 80 ? cleaned : cleaned[..80];
    }

    private static string UniqueSubdirectory(string parentDirectory, string baseName)
    {
        var candidate = Path.Combine(parentDirectory, baseName);
        if (!Directory.Exists(candidate) && !File.Exists(candidate))
        {
            return candidate;
        }

        for (var i = 2; i <= 999; i++)
        {
            var numbered = Path.Combine(parentDirectory, $"{baseName}-{i}");
            if (!Directory.Exists(numbered) && !File.Exists(numbered))
            {
                return numbered;
            }
        }

        return Path.Combine(parentDirectory, $"{baseName}-{Guid.NewGuid().ToString("N")[..6]}");
    }

    private static string DecodeUtf8Lossy(ReadOnlySpan<byte> bytes) =>
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false).GetString(bytes);
}
