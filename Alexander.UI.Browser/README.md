# Alexander.UI.Browser

Browser-side parts of Alexander. Today that is one thing: the **page reader**, a Chrome extension that reads the page you have
open, only when you press a button, and sends a short whitelist of fields to Alexander on the same PC.

| | |
|---|---|
| Folder | `page-reader\` (a Manifest V3 extension; no project file, no build step) |
| Level | outside the levels: it talks to the rest only over `http://127.0.0.1:47631` |
| Loaded by | you, in Chrome (`chrome://extensions`, Developer mode, Load unpacked); nothing installs it for you |
| Talks to | `Alexander.Service`'s `PageDataReceiver` (`Services\Connections\Connections.PageData.cs`) |
| Used by | the Services panel (`Alexander.Gui.Panels\Services\`), which shows what was read |
| Changing it costs | reload the extension in Chrome; nothing in Alexander restarts |

Setup, use, the whitelist, what it never does and its limits are in `page-reader\README.md`.

## Both ends of the wire

The extension holds only a token and posts to the fixed port. The receiver is off until you make a token in the Services
panel, listens on `127.0.0.1` only, checks the `Host` and `Origin`, the bearer token and a request rate, accepts bodies of at
most 64 KB, and cuts every post down to the whitelist again whatever the extension sent. The rules of the receiver are in
`ARCHITECTURE.md` section 4.2; the extension's side is in `page-reader\README.md`.

If you change the whitelist, change it in all three places (`page-reader\filter.js`, the reader's own fields in
`page-reader\reader.js`, and `PageDataFilter.Clean` in `Alexander.Service`), or the extra fields are dropped at the first
filter that doesn't know them.

If you change the port (`pagePort` in `connections\settings.json`), change it in `manifest.json` and `popup.js` too.
