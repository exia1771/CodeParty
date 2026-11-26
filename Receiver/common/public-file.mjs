// Path-based authorization cannot prove the origin of a multiply-linked file.
// Receiver publication surfaces accept only a regular file with a verified
// single link. An unavailable/unknown link count is not evidence of safety.
// This policy is intentionally limited to local file publication/readback;
// it does not change the native Harness's filesystem permissions.
export function isSingleLinkFile(info) {
  return info?.isFile?.() === true && (info.nlink === 1 || info.nlink === 1n);
}
