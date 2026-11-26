using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using HarnessHub.Contracts.Desktop;
using HarnessHub.Contracts.Serialization;

namespace HarnessHub.Service;

internal sealed record TenantRecord(Guid TenantId, Guid ClientId, string Name, string TokenHash, string EnrollmentKeyHash, DateTimeOffset CreatedAt);
internal sealed record TenantRegistryFile(int Version, IReadOnlyList<TenantRecord> Tenants);

/// <summary>Private registry of independent client installations. It never opens a tenant database.</summary>
internal sealed class TenantRegistry
{
    public const int MaxTenants = 32;
    private readonly string root;
    private readonly string rootTokenHash;
    private readonly ConcurrentDictionary<Guid, TenantRecord> tenants = new();
    private readonly SemaphoreSlim gate = new(1, 1);

    public TenantRegistry(ServerSettings settings, string rootToken)
    {
        root = settings.DataDirectory;
        rootTokenHash = TenantCredential.Hash(rootToken);
        var registry = Path.Combine(root, "tenants.json");
        if (!File.Exists(registry)) return;
        if (new FileInfo(registry).Length > 1024 * 1024) throw new InvalidOperationException("Tenant registry is invalid.");
        var file = JsonSerializer.Deserialize<TenantRegistryFile>(File.ReadAllText(registry), HarnessJson.Options)
            ?? throw new InvalidOperationException("Tenant registry is invalid.");
        if (file.Version != 1 || file.Tenants.Count > MaxTenants) throw new InvalidOperationException("Tenant registry version or size is invalid.");
        var clients = new HashSet<Guid>();
        foreach (var tenant in file.Tenants)
        {
            if (tenant.TenantId == Guid.Empty || tenant.ClientId == Guid.Empty || !clients.Add(tenant.ClientId) ||
                tenant.TokenHash.Length != 64 || !tenant.TokenHash.All(char.IsAsciiHexDigit) ||
                tenant.EnrollmentKeyHash.Length != 64 || !tenant.EnrollmentKeyHash.All(char.IsAsciiHexDigit) ||
                !tenants.TryAdd(tenant.TenantId, tenant))
                throw new InvalidOperationException("Tenant registry contains invalid or duplicate identities.");
            _ = ReadToken(tenant);
        }
    }

    public bool IsEnrollmentToken(string token) => TenantCredential.Matches(token, rootTokenHash);

    public TenantRecord? Find(Guid tenantId) => tenants.GetValueOrDefault(tenantId);
    public IReadOnlyList<TenantRecord> Snapshot() => tenants.Values.ToArray();

    public TenantRecord? AuthenticateDesktop(string token, Guid clientId) =>
        TenantCredential.TryRead(token, "hht", out var tenantId) && Find(tenantId) is { } tenant &&
        tenant.ClientId == clientId && TenantCredential.Matches(token, tenant.TokenHash) ? tenant : null;

    public string DirectoryFor(TenantRecord tenant) => Path.Combine(root, "tenants", tenant.TenantId.ToString("N"));
    public string TokenFileFor(TenantRecord tenant) => Path.Combine(DirectoryFor(tenant), "desktop-access-token");

    public string ReadToken(TenantRecord tenant)
    {
        var path = TokenFileFor(tenant);
        if (!File.Exists(path)) throw new InvalidOperationException("A tenant credential file is missing.");
        var token = DesktopTokenFile.ReadOrCreate(path);
        if (!TenantCredential.TryRead(token, "hht", out var tokenTenant) || tokenTenant != tenant.TenantId ||
            !TenantCredential.Matches(token, tenant.TokenHash))
            throw new InvalidOperationException("A tenant credential file does not match its registry entry.");
        return token;
    }

    public async Task<TenantEnrollmentResult> EnrollAsync(TenantEnrollmentRequest request, string credential, CancellationToken cancellationToken)
    {
        var name = request.ClientName?.Trim();
        if (request.ClientId == Guid.Empty || string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl))
            throw new GatewayFailure(422, "VALIDATION_ERROR", "A stable client ID and a name of 1–80 characters are required.");
        if (request.EnrollmentKey is null || request.EnrollmentKey.Length is < 32 or > 256 || request.EnrollmentKey.Any(char.IsWhiteSpace))
            throw new GatewayFailure(422, "VALIDATION_ERROR", "A private enrollment key of at least 32 characters is required.");
        await gate.WaitAsync(cancellationToken);
        try
        {
            var rootCredential = IsEnrollmentToken(credential);
            var authorizedTenant = AuthenticateDesktop(credential, request.ClientId);
            if (!rootCredential && authorizedTenant is null)
                throw new GatewayFailure(401, "DESKTOP_UNAUTHORIZED", "The enrollment credential does not authorize this client installation.");
            var existing = tenants.Values.SingleOrDefault(tenant => tenant.ClientId == request.ClientId);
            if (existing is not null)
            {
                if (!TenantCredential.Matches(request.EnrollmentKey, existing.EnrollmentKeyHash))
                    throw new GatewayFailure(403, "DESKTOP_UNAUTHORIZED", "This client installation does not hold the original enrollment proof.");
                return new TenantEnrollmentResult { TenantId = existing.TenantId, ClientId = existing.ClientId, AccessToken = ReadToken(existing), Name = existing.Name };
            }
            if (!rootCredential) throw new GatewayFailure(403, "FORBIDDEN", "This credential cannot create another client tenant.");
            if (tenants.Count >= MaxTenants)
                throw new GatewayFailure(429, "TENANT_LIMIT_REACHED", "The server has reached its configured tenant capacity.");
            var tenantId = Guid.NewGuid();
            var token = $"hht.{tenantId:N}.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))}";
            var tenant = new TenantRecord(tenantId, request.ClientId, name, TenantCredential.Hash(token), TenantCredential.Hash(request.EnrollmentKey), DateTimeOffset.UtcNow);
            ServerDataDirectory.EnsureExists(Path.Combine(root, "tenants"));
            ServerDataDirectory.EnsureExists(DirectoryFor(tenant));
            await DesktopTokenFile.WriteProtectedAsync(TokenFileFor(tenant), token);
            // Publish the durable registry before making a tenant routable in memory. Orphaned
            // directories after interrupted enrollment are never scanned or attached to clients.
            var records = tenants.Values.Append(tenant).OrderBy(item => item.CreatedAt).ToArray();
            await DesktopTokenFile.WriteProtectedAsync(Path.Combine(root, "tenants.json"),
                JsonSerializer.Serialize(new TenantRegistryFile(1, records), HarnessJson.Options));
            tenants[tenantId] = tenant;
            return new TenantEnrollmentResult { TenantId = tenant.TenantId, ClientId = tenant.ClientId, AccessToken = token, Name = tenant.Name };
        }
        finally { gate.Release(); }
    }
}

internal sealed class GatewayFailure(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}
