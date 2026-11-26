import { defineConfig } from 'vite';
import preact from '@preact/preset-vite';
import { fileURLToPath } from 'node:url';

// Build into ../dist before starting the Receiver management page.
export default defineConfig({
  plugins: [preact()],
  base: '/',
  build: {
    outDir: fileURLToPath(new URL('../dist', import.meta.url)),
    emptyOutDir: true,
    assetsDir: 'assets',
    // The page is served from loopback only; a single readable bundle is enough.
    modulePreload: { polyfill: false },
    chunkSizeWarningLimit: 400,
  },
});
