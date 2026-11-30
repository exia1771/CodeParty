// Stable import path for the shared Receiver control layer. The implementation lives in
// src/sdk-package.mjs so both paths use one read-only detector with one version comparison.
export { claudeSdkStatus } from './src/sdk-package.mjs';
