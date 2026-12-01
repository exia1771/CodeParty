/**
 * Read-only `admin/GetTeamConnectorsAsync(System.Guid)` query service, views, and desktop RPC handlers.
 */
export { createTeamConnectorsQueryService } from './service.mjs';
export {
  createTeamConnectorsDesktopHandler,
  createTeamConnectorsDesktopHandlers,
} from './desktop-handlers.mjs';
export {
  isConnectorAvailable,
  isEndpointReady,
  projectDesktopConnectorsResult,
  toConnectorView,
} from './views.mjs';
