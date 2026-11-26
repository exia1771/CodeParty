# Receiver browser preview engine

This optional engine displays a selected local HTML project from the current bound
workspace and relays its actual browser frames to the Hub's separate preview window.
It does not attach to the user's normal browser, browse arbitrary sites, expose a
debugging port, or open the user's browser profile.

On the **Receiver host**, in the Receiver installation's source directory, install the
pinned open-source Playwright Core dependency:

```sh
npm ci --prefix common/browser-preview --ignore-scripts
```

An installed Chromium browser (Playwright's isolated browser cache), Microsoft Edge
stable or Google Chrome stable is used. If there is no compatible browser already
installed, the operator can explicitly install the **isolated Playwright Chromium**
runtime (not a global browser or profile):

```sh
npm exec --prefix common/browser-preview -- playwright-core install chromium
```

On Linux, Chromium needs the normal host browser libraries and a working Chromium
sandbox. The Receiver does not automatically install system dependencies, run an
installer, or disable the browser sandbox. Use the official
[Playwright browser documentation](https://playwright.dev/docs/browsers) for the host.

Restart the Receiver's native session after preparing the engine. If the optional
package, a compatible browser, the current bound session, or Hub support is missing,
`browser_open` returns an explicit unavailable result rather than pretending to render.
