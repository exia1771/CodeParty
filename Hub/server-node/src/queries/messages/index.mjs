/**
 * Read-only conversation message slice: current-branch root/thread history with `before`
 * keyset pagination, author/reply/attachment projections, cleared-history filtering and desktop
 * history cards.
 */
export { createMessageQueryService } from './service.mjs';
export { createMessagesDesktopHandler } from './desktop-handlers.mjs';
export { toAttachmentView, toMessageView } from './views.mjs';
export { resolveStaleReason, toInteractionView } from './cards.mjs';
export {
  EMPTY_GUID,
  compareGuidD,
  inspectMessageQuerySchema,
  readGuidArray,
  readNullableInt,
} from './schema.mjs';
