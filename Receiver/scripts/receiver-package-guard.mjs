#!/usr/bin/env node
// The only supported artifact path is `node packaging/pack.mjs`, which selects Git-tracked
// runtime files, adds the current ui/dist build and audits the resulting tarball. A bare
// `npm pack` from the source tree is a debugging shortcut and must not produce a release file.
if (process.env.HARNESSHUB_STAGED_PACK !== '1') {
  console.error('Refusing to pack @codeparty/receiver from the source tree. Run `node packaging/pack.mjs` so the tracked allowlist and tarball audit are applied.');
  process.exit(1);
}
