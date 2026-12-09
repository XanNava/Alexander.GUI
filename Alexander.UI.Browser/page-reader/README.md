# Alexander page reader (Chrome extension)

Reads the page you have open - **only when you press a button** - keeps a short whitelist of fields and sends them to Alexander
on this PC. It is how the Services panel gets your Umpqua balances, your electricity / water / garbage details and the Xfinity
outage page without Alexander ever logging in anywhere.

Nothing is installed for you: this folder is a plain "unpacked" extension. Chrome only loads it when you tell it to.

## Set up (once)

1. In Alexander: **Services -> Umpqua Bank** (or any page-reader tab) -> **Make extension token**. The token is copied to your
   clipboard; it can't be shown again (a lost one is simply replaced). Alexander starts listening on `127.0.0.1:47631` only after
   a token exists.
2. In Chrome: open `chrome://extensions`, switch **Developer mode** on, press **Load unpacked** and pick this folder
   (`Alexander.UI.Browser\page-reader`; the **Open extension folder** button in the Umpqua tab opens it).
3. Pin "Alexander page reader" in the toolbar, open its popup, open **Alexander connection**, paste the token, **Save token**,
   then **Test** (it should say "Connected to Alexander"). Clear the clipboard afterwards.

## Use

1. Log in to the site yourself, in the normal Chrome window, and open the page that shows the data (the accounts list, the bill,
   the collection schedule, the outage page).
2. Click the extension. The first time on a site press **Allow this site** (Chrome shows its own permission prompt; if the popup
   closes, open it again). No site is built in - you allow each one yourself, and **Forget this site** (or Chrome's
   `chrome://extensions` -> Details -> Site access) takes it back.
3. Pick what the page is (Umpqua, Electricity, Water, Garbage, Comcast outage) and press **Preview**. That shows *exactly* what
   would be sent - nothing has left the page yet. If it found nothing, or the wrong thing, don't send.
4. Press **Send to Alexander**. The Services tab shows the data and when it was read.

## What it never does

- It never types, clicks, submits, navigates or transfers anything. It reads what is drawn on the page.
- It never reads what is typed into a box, never touches passwords, one-time codes, security answers or cookies, and refuses to
  run at all on a page that contains a password box.
- It never sends a full account number: any run of 8 or more digits is masked to its last four (four bullets and `6789`); an account's
  mask is kept as two bullets and its last four digits. E-mail addresses and phone numbers are removed from text.
- It never talks to anything but `http://127.0.0.1:47631` (Alexander on this PC). No other server, no analytics, no remote code.
  It has no background page and no content script, so it does nothing while you are not pressing its buttons.

## What is kept (the whitelist)

| Page | Fields |
| --- | --- |
| Umpqua Bank | per account: name, last 4 digits, balance, available (up to 12); per transaction: date, description, amount (up to 60) |
| Electricity / Water | amount due, due date, last bill, statement date, usage (value + unit) |
| Garbage | next pickup, service day, which bins (up to 6), one note |
| Comcast / Xfinity | a status line and up to 3 short messages |

The whitelist is applied three times: by the reader (it only looks for these), by `filter.js` before the preview, and again by
Alexander when the post arrives. Alexander keeps the result encrypted for your Windows account (DPAPI), under
`%AppData%\Alexander\connections`, never in a repo, and it expires by itself (Umpqua after 3 days, the utilities after 14, the outage page after 2 - `retentionDays`
per profile in `connections\settings.json` changes that). The tab's **Clear** button deletes it at once; **Turn page reader off** forgets the token and stops
the listener.

## Files

| File | What it is |
| --- | --- |
| `manifest.json` | Manifest V3: `activeTab`, `scripting`, `storage`; required host access only for `http://127.0.0.1:47631/*`; `https://*/*` is *optional* and requested one site at a time |
| `popup.html`, `popup.css`, `popup.js` | The whole interface: allow a site, preview, send, token |
| `reader.js` | The function injected into the page when you press Preview (read-only heuristics: labels, money, dates, table rows) |
| `filter.js` | The whitelist/scrubber applied before preview and send |

## Notes and limits

- The reading heuristics are generic (no site is baked in) and were only tried on made-up pages. Real pages differ; the preview is
  how you find out. If a site needs different handling, change `reader.js` - it is one self-contained function.
- Pages that draw their numbers inside an iframe or a canvas can't be read (only the top page is looked at).
- The port is fixed. If you change `pagePort` in Alexander's `connections\settings.json`, change it in `manifest.json` and
  `popup.js` too, and reload the extension.
- The token lives in Chrome's `storage.local` for this profile (not synced). All it can do is post the filtered fields to Alexander
  on this PC; **Forget token** in the popup, or **Turn page reader off** in Alexander, ends it.
