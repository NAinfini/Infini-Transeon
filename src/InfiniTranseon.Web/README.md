# Infini-Transeon web UI

The app's interface, hosted by the WinUI shell in WebView2. Outside WebView2 (or with `?mock=1`)
it talks to an in-page mock backend, so the whole UI runs in a normal browser.

```
npm ci
npm run dev        # http://localhost:5179 with the mock backend
npm run build      # dist/, copied into the app output by the App project build
npm run test:e2e   # Playwright: the three-step main flow against the mock
```

Mock switches: `?profiles=1` (saved games), `?update=1` / `?update=unsigned` (update prompt),
`?lang=zh-CN`, `?theme=dark`, `?startFail=engine.protocol.mismatch` (every start fails with that code).

Attach Playwright to the real app: start a Debug build with
`set WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--remote-debugging-port=9222` (Release builds also need
`INFINITRANSEON_WEBUI_DEBUG=1`), then `chromium.connectOverCDP('http://localhost:9222')`.
Set `INFINITRANSEON_DATA_DIR` to a folder to run the app on separate data instead of `%LOCALAPPDATA%\InfiniTranseon`.
Set `INFINITRANSEON_OVERLAY_DUMP_DIR` to a folder and a Debug EngineHost writes each applied overlay as `overlay-<seq>-<target>.png` (game frame with the overlay composed on top), the bare game frame as `overlay-<seq>-<target>-frame.png` and a `.json` of regions and lines (bounds, captured line count, sampled text colour, restore result) there, keeping the last 32.
API keys are then stored under Credential Manager names tied to that folder, so such a run never sees the player's keys.
