/**
 * Read-only `admin/GetTeamAgentsAsync(System.Guid)` query service, views, and desktop RPC handlers.
 */
export { createTeamAgentsQueryService } from './service.mjs';
export {
  createTeamAgentsDesktopHandler,
  createTeamAgentsDesktopHandlers,
} from './desktop-handlers.mjs';
export {
  projectDesktopAgentsResult,
  toAgentAdminView,
  toLifetimeCostView,
  toQuotaView,
} from './views.mjs';
