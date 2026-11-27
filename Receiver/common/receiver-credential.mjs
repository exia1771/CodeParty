// TenantAccessTokenGenerator wraps a tenant ID and a 32-byte hex secret.
// Older Hubs issued a 32-byte base64url secret directly after hhr_.
export const receiverCredentialFormat = /hhr_(?:hhc\.[a-f0-9]{32}\.[a-f0-9]{64}|[A-Za-z0-9_-]{43})/;
export const receiverCredentialPattern = new RegExp('^' + receiverCredentialFormat.source + '$');
