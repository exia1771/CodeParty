# Receiver Browser Preview Engine (`Receiver/common/browser-preview`)

[简体中文](README.md) ｜ **English** ｜ Back to Shared Core: [../README.en.md](../README.en.md) ｜ Back to Receiver Overview: [../../README.en.md](../../README.en.md)

This optional engine displays a selected local HTML project from the current bound workspace inside an isolated headless browser and relays its live frames to the Hub's separate **Browser Use** preview window. It does not attach to the user's normal browser, browse arbitrary external websites, expose a debugging port, or open the user's browser profile.

On the **Receiver host**, from the **`Receiver/` directory**, install the pinned open-source Playwright Core dependency:

- **Linux / WSL2 Bash**:
  ```sh
  npm ci --prefix common/browser-preview --ignore-scripts
  ```
- **Windows PowerShell**:
  ```powershell
  npm.cmd ci --prefix common/browser-preview --ignore-scripts
  ```

An installed Chromium browser (Playwright's isolated browser cache), Microsoft Edge stable, or Google Chrome stable is used. If no compatible browser is installed on the host, you can explicitly install the **isolated Playwright Chromium** runtime (not a global browser or profile):

```sh
npm exec --prefix common/browser-preview -- playwright-core install chromium
```

(In Windows PowerShell, use `npm.cmd` instead of `npm`.)

On Linux / WSL2, Chromium needs standard host browser libraries and a working Chromium sandbox. The Receiver does not automatically install system dependencies, run an OS package installer, or disable the browser sandbox; see the official [Playwright browser documentation](https://playwright.dev/docs/browsers) for host prerequisites.

Restart the Receiver's native session after preparing the engine. If the optional package, a compatible browser, the current bound session, or Hub support is missing, `browser_open` returns an explicit unavailable result rather than pretending to render.
