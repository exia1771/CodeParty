using System.Globalization;
using Microsoft.Data.Sqlite;

namespace HarnessHub.Service;

/// <summary>
/// Resolves complete credential digests before a worker can run startup maintenance.
/// Only already registered tenant databases are opened, always read-only and without EF.
/// </summary>
internal sealed class NativeCredentialResolver(TenantRegistry registry) : IDisposable
{
    private readonly SemaphoreSlim readers = new(8, 8);

    public async Task<TenantRecord?> ResolveAsync(string token, PathString path, CancellationToken cancellationToken)
    {
        if (registry.IsEnrollmentToken(token) || token.StartsWith("hht.", StringComparison.Ordinal) ||
            TenantCredential.TryRead(token, "hhd", out _) || TenantCredential.TryRead(token, "hhi", out _)) return null;
        var prefixed = token.StartsWith("hhr_", StringComparison.Ordinal) ? token[4..] : token;
        IReadOnlyList<TenantRecord> candidates;
        if (TenantCredential.TryRead(prefixed, "hhc", out var tenantId))
            candidates = registry.Find(tenantId) is { } candidate ? new[] { candidate } : Array.Empty<TenantRecord>();
        else
            candidates = registry.Snapshot(); // Receiver-proposed tokens deliberately have no Hub prefix.
        if (candidates.Count == 0) return null;
        var route = path.Value?.TrimEnd('/') ?? "";
        var receiver = string.Equals(route, "/api/v1/receivers/announce", StringComparison.OrdinalIgnoreCase);
        var metadata = string.Equals(route, "/api/v1/meta", StringComparison.OrdinalIgnoreCase);
        var digest = TenantCredential.Hash(token); // Hash the full hhr_ credential, never the stripped routing hint.
        await readers.WaitAsync(cancellationToken);
        try
        {
            TenantRecord? match = null;
            foreach (var tenant in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await MatchesAsync(tenant, digest, receiver || metadata, !receiver || metadata, cancellationToken)) continue;
                if (match is not null) return null; // An opaque secret shared by two tenants is ambiguous and unusable.
                match = tenant;
            }
            return match;
        }
        finally { readers.Release(); }
    }

    private async Task<bool> MatchesAsync(TenantRecord tenant, string digest, bool receiver, bool connector, CancellationToken cancellationToken)
    {
        var database = Path.Combine(registry.DirectoryFor(tenant), "harnesshub.db");
        if (!File.Exists(database)) return false;
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = database,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString();
        try
        {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 1;
            command.CommandText = "SELECT " + string.Join(" OR ",
                (connector ? new[]
                {
                    "EXISTS (SELECT 1 FROM access_tokens t JOIN connectors c ON c.id=t.connector_id JOIN agents a ON a.id=c.agent_id " +
                    "WHERE t.token_digest=$digest AND t.revoked_at IS NULL AND (t.expires_at IS NULL OR t.expires_at>$now) " +
                    "AND c.revoked_at IS NULL AND a.archived=0)"
                } : Array.Empty<string>()).Concat(receiver ? new[]
                {
                    "EXISTS (SELECT 1 FROM receiver_credentials r WHERE r.token_digest=$digest AND r.revoked_at IS NULL)"
                } : Array.Empty<string>()));
            command.Parameters.AddWithValue("$digest", digest);
            if (connector)
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
            return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0;
        }
        catch (SqliteException)
        {
            // Never initialize or migrate an unreadable/unrecognized store to answer an
            // untrusted credential. A later authorized desktop can repair/start its tenant.
            throw new GatewayFailure(503, "SERVICE_UNREACHABLE", "A tenant credential store is unavailable; retry shortly.");
        }
    }

    public void Dispose() => readers.Dispose();
}
