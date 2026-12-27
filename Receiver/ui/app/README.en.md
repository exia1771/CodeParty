# Receiver Web Console (`Receiver/ui/app`)

[简体中文](README.md) ｜ **English** ｜ Back to Receiver Overview: [../../README.en.md](../../README.en.md) ｜ Root: [../../../README.en.md](../../../README.en.md)

Frontend source code for the local management console (**Code Party · Receiver Web UI**), served by `harnesshub-receiver-console.service` on Linux / WSL2 or a current-user sign-in background process on Windows (built with Vite, Preact, `@preact/signals`, and TypeScript). Manual `bash scripts/service.sh ui` / `node .\scripts\windows-service.mjs ui` remains available before the first install or while debugging. The console supports **English** and **简体中文** (following your browser language by default, persisting manual selections to `localStorage['receiver-ui-lang']`, and supporting `?lang=en` / `?lang=zh-CN` URL previews without overwriting saved preferences). Run all commands below from the **`Receiver/` directory** (`cd Receiver` from the repository root first).

The dashboard offers cards and a list, status filters, and sorting by name or recent activity. Select a receiver to open its detail drawer, switch instances or expand the editor. Esc returns to the dashboard. Existing `#/<target>/<tab>` links open the corresponding drawer. On narrow screens, use the top-left navigation button. Settings at the top right include theme, language and shortcuts.

## Build & Testing

**The repository does not check in prebuilt `ui/dist/` assets.** Before starting the web console for the first time, or after editing frontend source files in this directory, build from `Receiver/`:

- **Windows PowerShell** (use `npm.cmd` to avoid `npm.ps1` execution policy blocks):
  ```powershell
  npm.cmd --prefix ui/app ci
  npm.cmd --prefix ui/app run build
  node --test ui/test/server.test.mjs ui/test/service.test.mjs
  ```
- **Linux / WSL2 Bash**:
  ```bash
  npm --prefix ui/app ci
  npm --prefix ui/app run build
  node --test ui/test/server.test.mjs ui/test/service.test.mjs
  ```

After a frontend build finishes, simply refresh your browser—`ui/server.mjs` reloads `ui/dist/index.html` on each request without requiring a console process restart. If you modified `ui/server.mjs` or backend scripts under `scripts/`, run `sudo systemctl restart harnesshub-receiver-console.service` on Linux / WSL2; on Windows, end the running `node .../ui/server.mjs` process and run `install` / `start` again (or sign in again); a manually started foreground page still restarts with `Ctrl+C` in its terminal.

## Standalone Mock Server

To preview the UI or test bilingual flows without connecting to real system services or touching local configurations, run the built-in mock server from `Receiver/` (requires `ui/dist/` to be built first):

```bash
node ui/app/scripts/mock-server.mjs                                    # http://127.0.0.1:5629/
node ui/app/scripts/mock-server.mjs --empty --port 5630                # Preview the first-time empty state onboarding page
node ui/app/scripts/mock-server.mjs --ready                            # Every synthetic instance is ready
node ui/app/scripts/mock-server.mjs --lang en                          # Set initial demo language (auto | zh-CN | en, or visit ?lang=en)
```

`scripts/mock-server.mjs` uses in-memory mock state and simulated actions and never modifies real receiver instances on your machine.

## Opt-in browser acceptance checks

After building the UI, run `ui/test/admin-readiness-browser.test.mjs` from `Receiver/` to exercise the rendered page at 420 CSS pixels. Point both environment variables at an existing local Playwright Core ESM entry (`index.mjs`) and Chromium executable; no dependency is installed by the check itself.

```bash
RECEIVER_UI_TEST_BROWSER_MODULE=/absolute/path/to/playwright-core/index.mjs \
RECEIVER_UI_TEST_BROWSER_BIN=/absolute/path/to/chromium \
node --test ui/test/admin-readiness-browser.test.mjs
```

On Windows set the same variables with `$env:RECEIVER_UI_TEST_BROWSER_MODULE` and `$env:RECEIVER_UI_TEST_BROWSER_BIN` before invoking Node. Under WSL use a Linux-filesystem temporary profile (`TMPDIR`), not a mounted Windows drive. When neither variable is set these checks are explicitly skipped; with both set, launching the browser is part of the test, not a skip condition.

The test serves the built UI via the actual loopback HTTP server with in-memory fixture actions. It checks keyboard cancellation before any update mutation, confirmed pre-submission rejection and restoration, maintenance retention on an unconfirmed receipt, and NativeFollow's version-conflict recovery without an automatic restart. No real Harness, credential, public download, installer, or system service is used; real OS input/DPI and installation or service lifecycle still require independent acceptance.

## Directory Layout

| Path | Description |
| --- | --- |
| `src/store.ts` | State snapshots, active instance and tab routing (`#/<target>/<tab>`), serialized write actions with automatic refresh, toast notifications, confirmation modals, and language preference. |
| `src/drafts.ts` | Per-`(instance × editor)` uncommitted draft isolation that survives instance/tab switches and reconciles on every status refresh. |
| `src/lib/draft.ts` | Pure CAS draft reconciliation: automatically tracks external refreshes when untouched and surfaces conflicts when local edits collide with an external version bump. |
| `src/lib/settings.ts` / `extensions.ts` | Form ↔ JSON conversion and frontend validation for model catalogs, unit pricing, extension definitions, and local bindings for shared MCP servers. |
| `src/lib/logs.ts` | Parsers for `journalctl -o short-iso` output and structured JSON receiver log lines. |
| `src/tabs/` | Five main instance workspace tabs: Overview, Models & Pricing, MCP & Skills, Credentials & Proxy, and Logs. The native extension catalog under MCP & Skills appears only when the adapter declares support; shared MCP bindings from Hub do not depend on it. |
| `src/dialogs/` | Add Receiver, Receiver Credential, Program Updates, Linux Administrator Authorization, Command Palette (`Ctrl+K`), Action Confirmation, Recent Operations, and Keyboard Shortcuts (`?`). |

`src/lib/` uses erasable TypeScript type syntax only so `ui/test/server.test.mjs` can import and test modules directly in Node.js.

## Security & UI Constraints

- **Default Hub URL & Pairing Mode**: `AddReceiver.tsx` enables `hhr_` friend discovery only when the target URL matches the console's startup `HUB_URL` (default `http://127.0.0.1:5617`); changing the URL inside the dialog switches to single-friend Access Token pairing.
- **Strict CSP & Self-Hosted Assets**: Enforces `script-src 'self'; style-src 'self'; font-src 'self'` with no inline scripts or inline style tags; the Outfit font is bundled locally with zero external CDN requests.
- **Write-Only Secrets**: Receiver credentials, Access Tokens, API keys, and single-request sudo passwords are sent only via localhost POST requests with one-time CSRF token validation into backend `stdin`; neither the UI nor the API ever echoes or persists plaintext secrets.
- **Explicit Modal Confirmation**: Destructive actions and service lifecycle changes require explicit modal confirmation naming the target instance and impact scope.
- **Accessibility & Graceful Fallbacks**: Frosted-glass effects apply only to sidebars, top bars, modals, and banners; tables, code/JSON editors, and log views use opaque backgrounds and respect `prefers-reduced-motion`, `prefers-reduced-transparency`, and high-contrast modes.
