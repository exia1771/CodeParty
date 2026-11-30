/**
 * Public entry point for the Hub desktop RPC slice. This is library code only: no HTTP route,
 * authentication, session, tenant routing or business method is installed here.
 */
export {
  arrayOf,
  booleanBinder,
  bindArguments,
  createBinderRegistry,
  defineDto,
  enumOf,
  int32Binder,
  int64Binder,
  jsonBinder,
  nullable,
  numberBinder,
  stringBinder,
  SUPPORTED_PARAMETER_TYPES,
  timestampBinder,
  uuidBinder,
} from './binding.mjs';
export { parseDesktopCall } from './call.mjs';
export { createDesktopRpcDispatcher } from './dispatcher.mjs';
export { createRequestId, errorEnvelope, internalError, successEnvelope } from './errors.mjs';
export { projectMessageReceipts, projectMetaCapabilities, RESPONSE_PROJECTIONS } from './projections.mjs';
