using HarnessHub.Contracts;
using HarnessHub.Contracts.Events;
using HarnessHub.Remote;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data.Connection;

/// <summary>
/// One connection generation: proxies bound to a single <see cref="RemoteServiceFactory"/> with fixed
/// options. A new address or token always means a new generation; the old factory is disposed, so a call
/// still holding the old set fails instead of reaching the new server.
/// </summary>
/// <param name="Endpoint">Null for the fixed in-memory set used by checks.</param>
/// <param name="Factory">Null for the fixed in-memory set used by checks.</param>
public sealed record ServiceSet(
    long Generation,
    ServerEndpoint? Endpoint,
    RemoteServiceFactory? Factory,
    IQueryService Queries,
    ICommandService Commands,
    IAdminService Admin,
    IEventStreamService Events,
    IReceiverResourceService? Resources,
    IReceiverMemoryService? Memory = null);

/// <summary>A service call made while no server is configured; shown with the 连接服务 hint.</summary>
public sealed class ServerNotConnectedException() : Exception(Loc.T("Ui.0119"));

/// <summary>The service's answer to a tenant enrollment, as the client uses it (mapped from the contract DTO).</summary>
public sealed record TenantEnrollment(Guid TenantId, string AccessToken, Guid ClientId, string Name);

/// <summary>
/// Registers this computer's tenant using the service's initialization token. <paramref name="enrollmentKey"/> is this
/// computer's secret proof: re-enrolling the same (public) client id returns the existing tenant only when it matches.
/// </summary>
public delegate Task<TenantEnrollment> TenantEnroller(ServerEndpoint initial, Guid clientId, string clientName, string enrollmentKey, CancellationToken cancellationToken);

/// <summary>The enrollment answer does not belong to this computer (other client id, or token / tenant mismatch); nothing is saved.</summary>
public sealed class TenantEnrollmentMismatchException() : Exception(Loc.T("Ui.0120"));
