# Proxy Deck

A lightweight Windows tray app that starts CLIProxy on demand and shows your
Codex accounts' remaining quotas. The first-run wizard installs missing CLIProxy
components and offers optional Tailscale access and Auto Warm. Proxy Deck does
not start automatically with Windows.

## Installation

[Download Windows installer](https://github.com/dynamarley/proxy-deck/releases/latest/download/ProxyDeck-Setup.exe)
| [Download ZIP](https://github.com/dynamarley/proxy-deck/releases/latest/download/ProxyDeck-Windows-x64.zip)
| [All releases](https://github.com/dynamarley/proxy-deck/releases)

1. Download **`ProxyDeck-Setup.exe`** using the installer link above and
   open it. If you download the ZIP, extract the entire archive first.
2. Choose a CLIProxy folder. If CLIProxy is missing, the wizard installs it. For
   an existing setup, select the folder containing `cli-proxy-api.exe` and
   `config.yaml`, then enter its **management key**. This is different from the
   client API key.
   For CLIProxy v8 configurations, the wizard applies your selected API port and
   backs up the previous configuration. Legacy configurations must already use
   the selected port; a mismatch is reported before installation changes.
3. Optionally enable **Tailscale** and **Auto Warm**. Both are off by default for
   new installations.
4. Review your choices and select **Install & prepare**.
5. Select **Connect Codex account** and sign in through your browser. Repeat for
   each account you want to use.
6. Open the **Proxy Deck** desktop shortcut whenever you need it. Click its
   system tray icon to see remaining quotas and reset times.

The app installs under `%LOCALAPPDATA%\ProxyDeck`. New CLIProxy installations
default to `%LOCALAPPDATA%\CLIProxyAPI`. End users do not need Git, PowerShell
commands, or a source build.

**Requirements:** Windows 10/11 **x64**, [.NET Framework 4.8](https://dotnet.microsoft.com/download/dotnet-framework/net48),
an internet connection for initial downloads, and a supported Codex account.
ARM64 and 32-bit Windows are not supported in this release. The Proxy Deck
interface and documentation are in English. Windows administrator approval is
needed only for optional Tailscale installation and service setup; daily use
does not require elevation.

Proxy Deck releases are currently unsigned. Windows SmartScreen or an
organization's device policies may restrict installation.

## Components

| Component | Purpose | Installation behavior |
| --- | --- | --- |
| [CLIProxyAPI](https://github.com/router-for-me/CLIProxyAPI) | Exposes your accounts through a local, OpenAI-compatible API | Downloads the verified `8.0.44` Windows package if missing; does not automatically replace an existing executable |
| [Codex Fleet Manager](https://github.com/doer-ee/cpa-plugin-codex-fleet-manager) | Reads remaining quotas and reset times | Installs the verified `0.4.3` plugin; optional weekly quota routing; model retries stay disabled |
| [Tailscale](https://tailscale.com/download/windows) | Private access to your dashboard from your phone | Installs or uses an existing installation only when selected |
| Auto Warm | Activates a new quota window with a small request when needed after reset | An optional Fleet Manager feature; no separate Windows scheduled task |

CLIProxy and Fleet Manager archives are downloaded directly from their official
GitHub releases and checked against pinned SHA-256 hashes. The official
Tailscale MSI must have a valid **Tailscale Inc.** Authenticode publisher
signature before it can run. Third-party binaries are not bundled in this
repository or the Proxy Deck release package. See
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for project links and licenses.

## Tailscale options

- **Disabled:** Quota tracking and the local API work without Tailscale. An
  existing Tailscale installation is not managed.
- **Shared use:** Leave **Run Tailscale only while Proxy Deck is open** unchecked
  if you use Tailscale for other tasks. Proxy Deck does not stop its service on
  exit or change its automatic startup setting.
- **On-demand use:** Check that option to set the service to manual startup and
  stop it when you exit Proxy Deck. Previous service settings are backed up.

Tailscale service setup enables background operation so a separate Tailscale
tray window is not required. You still need to sign in to Tailscale and enable
HTTPS/Serve for your tailnet. The wizard links to those steps; it does not
create accounts on your behalf. Sign in to the same tailnet on your phone.
**Copy phone link** discovers this computer's current address automatically.
The phone link opens Proxy Deck's combined quota page for every connected
Codex and Claude account, including Claude accounts outside Auto Warm. Paste
the CLIProxy management key from **Copy management key**, then select
**Refresh limits**. The page keeps the key in that tab's session only, stops
after a rejected key, and never polls or sends chat requests. Unavailable
accounts remain visible with a quota status instead of disappearing.

The existing phone URL is preserved. Proxy Deck adds one specific Tailscale
Serve path for its embedded page; other requests still go to CLIProxy.
The page listener binds only to loopback, uses an available local port, and
stops with the managed system. No separate service or administrator setup is
needed for the listener.

CLIProxy remains bound to loopback. When Tailscale is selected for a new setup,
only loopback proxy headers are trusted and remote management still requires
the management key. The management API is not exposed directly to the public
internet. Automatic Tailscale configuration of an existing setup requires the
CLIProxy v8 configuration format; older layouts must be migrated first.

Fleet Manager's standalone dashboard defaults to English in a fresh browser
session. If you previously selected another language in that third-party
dashboard, use its language selector to switch back to English. Windows and
third-party sign-in pages may follow their own language preferences.

## Weekly quota routing

In **Setup & components**, enable **Prefer weekly quota; keep the active account
when close**. The current account stays preferred while its weekly quota is
within **10 percentage points** of the fullest usable account. For example,
with 43%, 46%, and 41% remaining, using the 46% account down to 42% or 40%
does not switch accounts. Its 5-hour quota running out or the account becoming
unavailable releases the preference. A weekly lead **greater than 10 points**
also permits a switch. The confirmed preference survives app restarts.

Without a usable current account, choose the account with the most weekly
quota remaining. Fleet Manager still skips exhausted or blocked accounts and
handles immediate failover between Proxy Deck polls.

Proxy Deck updates Fleet's plugin priorities using the latest cached quotas
on each background maintenance poll (every 90 seconds). Actual
quota freshness follows Fleet Manager's refresh schedule; this is not a live
upstream quota reading for every request. Unknown, invalid, expired and monthly
windows receive no weekly preference. With no safe selection, Fleet allows
CLIProxy's normal fallback.

Keep every Codex account at the same **CLIProxy account priority** (normally
`0`) so routing and Auto Warm can see them all. This option manages only
**Fleet plugin priorities**, replacing manual plugin pins while enabled.
Disabling it through Setup turns off Fleet routing; the last plugin priority
values remain stored. Automatic updates run only while Proxy Deck is open.

## Auto Warm recommendations

The recommended settings are **check 1 minute after reset**, probing on
unconfirmed rosters disabled, and model retries
disabled. Fleet Manager reads the actual quota first. If needed, it sends one
small Codex request and verifies the result. It does not unconditionally send
requests to every account at fixed times.

To monitor all accounts together, give them the same CLIProxy account priority
(`0` is recommended). Fleet Manager monitors the highest confirmed priority
tier when priorities differ. Proxy Deck does not change CLIProxy account
priorities automatically. Warmup requests can use a small amount of quota and do not
guarantee that a new window will start or that additional quota will appear.
Your account provider's service terms apply.

**Auto Warm and the phone dashboard do not run while the system is stopped.**
Click the **Auto Warm** switch in the panel to enable or disable it immediately.
The confirmed choice is saved for the next launch. You can also configure it
under **Setup & components**.

## Daily use

### Optional manual account priority

Select **Edit order** in the tray panel or **Account priority…** in its menu.
Move Codex accounts up or down, select **Use my account order**, then **Save**.
The **Priority** switch in the compact panel turns the saved order on or off
immediately, including while the system is stopped.

With priority **on**, the first usable account in your list takes precedence;
unavailable or exhausted accounts are skipped. A higher account can regain
priority when its quota recovers. New accounts follow the saved list. With
priority **off**, the existing weekly-quota policy resumes, including its
ten-percentage-point stability rule. If weekly routing is disabled in Setup,
turning priority off restores ordinary Fleet scheduling. Your order is retained
for the next time you enable it.

The order does not redeem reset credits or change Claude's explicit-only use.
Editing the order reads local account information without refreshing upstream
quota or replacing the displayed limit snapshot.

### Optional Claude Auto Warm

For an existing Claude OAuth account, assign the credential prefix
`manual-claude`, set its `request_retry` to `0`, and enable **Include an existing
manual-claude account in Auto Warm** in Setup. Exactly one enabled account with
that prefix is required. The main **Auto Warm** switch controls both Codex and
Claude. Claude quotas appear as a separate card in the tray panel.

Claude usage is checked every five minutes while Proxy Deck is running. When
the 5-hour window is inactive or has reset, and weekly quota is available,
the worker sends one small request using
`manual-claude/claude-opus-5-5(high)` and verifies usage afterward. The reset
delay also applies to Claude. Attempts are reserved on disk before sending;
failed or unverified attempts are not automatically repeated for that window.
Unknown quota evidence and an enabled model retry chain prevent warmup.

Outside this opt-in warmup, use Claude only by explicitly selecting that model.
Keep **force-model-prefix** enabled so the prefixed credential cannot serve
unprefixed requests, and do not alias GPT model names to Claude. Codex account
scheduling remains in Codex Fleet Manager; Claude is never its fallback.

- **Click the tray icon:** See each account's remaining 5-hour and weekly or
  monthly quota, along with reset times.
- **Tray logo:** A red Proxy Deck logo while the system is enabled, gray when
  stopped. Hover over it to see remaining 5-hour percentages; open the panel for
  all limits. Windows may place it in the hidden-icons menu; drag it onto the
  taskbar if you want it always visible.
- **Auto Warm switch:** Applies the change through Fleet Manager and saves it
  after confirmation. CLIProxy must be running.
- **Tailscale switch:** Turns this app's phone access on or off while keeping
  the local proxy running. In on-demand mode it also stops the Tailscale service.
  In shared mode it removes only this app's root Serve handler and leaves other
  Tailscale connections and paths running. If initial setup is required, the
  switch opens the setup wizard with Tailscale selected.
- **Refresh:** Loads the displayed limits only when clicked. On startup, the
  panel asks you to refresh; opening or leaving it visible does not update its
  percentages. Codex upstream refresh requests are limited to once per minute;
  Claude usage is read on each explicit refresh. Background routing and Auto
  Warm keep running independently without changing the displayed snapshot.
  The footer shows the age of that last snapshot.
- **Account list:** The compact panel keeps its controls visible as accounts
  are added. Scroll over the account cards or drag the slim scrollbar to see
  more accounts. The scrollbar appears only when needed; Page Up, Page Down,
  Home, and End also navigate the list.
  Codex cards also show **Manual resets**, the remaining manual quota reset
  credits reported by Fleet Manager. Zero means none remain; a dash means
  the count is unavailable. The count updates with Refresh, and displaying it
  never spends a reset credit.
  Claude cards show the overall weekly allowance and a separate **Fable weekly**
  allowance when Anthropic reports it. **Manual resets** counts saved reset
  grants; **Fable resets** is the Fable-specific portion of that total. Paused,
  expired and future grants are excluded. Viewing these counts never redeems
  a grant. Claude data is refreshed with the same explicit Refresh button.
- **Quota dashboard:** Opens Fleet Manager's detailed quota dashboard. Use
  **Copy management key** if it asks for authentication.
- **CLIProxy dashboard:** Opens CLIProxy's management panel at the configured
  local port. Available in the panel and the tray menu. Sign in with your
  management key when prompted; the key is never included in the URL.
- **Connect Codex account:** Adds an account through your browser.
- **Stop system:** Stops the managed proxy while leaving the tray app ready.
- **Exit and stop system:** Stops managed components and exits the tray app.
  The panel's **×** button only hides it.

Leave **Also manage the existing CLIProxy process** unchecked if you want an
existing proxy to keep running independently. Proxy processes started by Proxy
Deck itself are still stopped on exit. Avoid using another launcher or service
to manage the same proxy. Disable old startup tasks yourself in Windows; the
wizard does not delete other applications' scheduled tasks.

## T3 Code and other clients

The default OpenAI-compatible base URL is `http://127.0.0.1:8317/v1`. Choose
**Copy client API key** from the tray menu. Do not use the management key in
model clients. New installations generate two separate random keys.

Add a custom OpenAI-compatible provider in T3 Code or your preferred client,
then enter that address and the client API key. Select a model supported by
your CLIProxy setup. Proxy Deck does not automatically change T3 Code, Codex
CLI, or your existing model configuration.

## Updates, repair, and removal

Exit Proxy Deck from the tray before opening a new `ProxyDeck-Setup.exe`.
The previous app binary is saved as `.previous`, and your settings are kept.
Dependencies are not silently updated. **Setup & components** shows which
versions will be installed or verified.

You can rerun the wizard after a failed download. Completed, verified downloads
are reused. Before changing an existing YAML configuration, the wizard creates
a timestamped `.proxydeck-*.bak` backup beside it. Account files are not deleted.

To uninstall, open **Windows Settings → Installed apps → Proxy Deck → Uninstall**.
The uninstaller stops the managed system and removes Proxy Deck's program
files. Your accounts, keys, settings, CLIProxy, and Tailscale are kept; remove
those separately if needed. To restore previous Tailscale service and startup
settings, run `Restore-Autostart.ps1` as administrator using the same Windows
account. The script is included in the ZIP and installed app folder.

## Troubleshooting

| Problem | What to check |
| --- | --- |
| API port unavailable on 127.0.0.1 | Close the other local server or choose a free API port. Tailscale Serve may use the same port on its own network address; Proxy Deck checks the loopback endpoint separately. The wizard updates `server.port` in an existing v8 `config.yaml`. For legacy configurations, match the port manually before applying setup. |
| Management key rejected | Enter the correct management key in the wizard. Automatic authentication retries are paused after a rejection; use Refresh after correcting the key. |
| No quotas displayed | Connect a Codex account and select Refresh. Check whether CLIProxy account priorities differ. |
| Tailscale is connected but the phone dashboard fails | Use the same tailnet on your phone. Windows, CLIProxy, and HTTPS/Serve must be running and ready. |
| Download or hash verification failed | Check your connection and try again. GitHub rate limits or network restrictions may delay installation. |
| Service permission missing | Rerun setup with Tailscale selected and complete the Windows administrator prompt. |
| Tray icon missing | Open the hidden-icons arrow and drag Proxy Deck onto the taskbar. |

The log is at `%LOCALAPPDATA%\ProxyDeck\proxy-deck.log`. Keys, upstream response
bodies, and OAuth tokens are not logged. Do not attach account files,
settings.json, or your CLIProxy configuration to public issue reports.

## Development and releases

No additional package manager is required. Build with the Windows .NET
Framework C# compiler:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\ProxyDeck\Build.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\ProxyDeck\Package.ps1
```

`artifacts/` contains the Setup EXE, ZIP, and SHA256SUMS file.
`--verify <report.json>` checks configuration editing, encryption, and archive
boundaries. `--integration-test <report.json>` downloads official dependencies,
installs an account-free CLIProxy in a temporary directory on a separate port,
and verifies local startup, shutdown, and warmup settings through the real API.
It does not change the live user installation or Tailscale service.

GitHub Actions builds on Windows and runs both verification modes plus the quota
parser self-test. Existing v8 installation tests also change the API port,
verify the previous configuration backup, and restart on the selected port.
Pushing a `v*` tag creates a GitHub Release after the checks pass. The workflow uses your
repository's address automatically. Update dependency versions and hashes
together in `ProxyDeck/Dependencies.cs`, then rerun the integration test.

Proxy Deck uses WinForms and .NET Framework. It does not require Electron,
WebView, or a Node runtime, and it includes no telemetry. This is an independent
project, not an official OpenAI, CLIProxyAPI, Fleet Manager, or Tailscale product.
