# DualLink

[![license](https://img.shields.io/badge/license-MIT%20%2B%20Commercial-blue.svg)](#license)

**Merge your PC's internet connections into one faster, more reliable connection.**

DualLink is a Windows 11 tray app (.NET 10) that load-balances internet traffic over several links at once:

- one or more of the PC's own adapters (wired LAN, Wi-Fi, a second router, a phone's plain USB tethering...), and
- an Android phone's mobile data through [**ProxyApp**](https://github.com/ivikasrana/ProxyApp) (server mode),
  reached over USB tethering, the phone's hotspot or the same router.

Every new connection goes to the least-busy link (by weight), so browsers, download managers and anything else
that opens many connections use all links together. If a link drops, traffic moves to the others.

## Features

- Merge 2, 3 or more adapters plus the phone, each with its own weight (0 turns a link off).
- Local proxy on `127.0.0.1:7890` (HTTP + SOCKS5) for browsers, desktop apps and any CLI.
- Optional **virtual NIC** (Wintun + tun2socks) that balances *every* app, even ones without proxy settings.
- Manual pairing with ProxyApp (no camera needed), automatic re-discovery when the phone's address changes.
- Automatic failover with health probes, live per-link status and speed test.
- Remembers your last working settings and can restore them from the tray.

## Requirements

- Windows 10/11 x64 (the published exe is self-contained, no .NET install needed).
- For the phone link: an Android phone running [ProxyApp](https://github.com/ivikasrana/ProxyApp) in server mode.
- For the virtual NIC: admin rights (one UAC prompt each time it starts, none with Start with Windows on).

## Use

1. Phone: open ProxyApp, start the server (mobile data on). Connect USB tethering or join its hotspot.
2. PC: run `DualLink.exe`. Tray > Find phone looks at every adapter's gateway, then scans each small network.
   No camera for the QR code? **Settings > Pair manually**: type the SOCKS5 address and Password that ProxyApp
   shows under "Proxy address", press **Test** (route, info port, SOCKS + key, internet through the phone are
   checked one by one), then **Use this phone**.
3. **PC adapter to phone** (Settings) picks which adapter reaches the phone (USB tether or Wi-Fi). Automatic =
   the adapter whose network holds the phone's address. Phone connections are pinned to that adapter.
4. **Internet adapters to merge** (Settings): tick 1, 2, 3 or more adapters; each becomes its own link with its
   own weight. None ticked = the automatically picked LAN adapter. Each needs its own internet (default gateway).
5. Choose who uses the balancer (tray):
   - **Browsers & desktop apps**: "Windows system proxy" (Edge, Chrome, Firefox on default settings, most apps).
   - **Command line**: open PowerShell / Command Prompt with `HTTP_PROXY`, `HTTPS_PROXY`, `ALL_PROXY` set, or copy
     the variables (PowerShell, cmd, bash/WSL).
   - **Any app with its own proxy setting**: copy the address `127.0.0.1:7890` (HTTP or SOCKS5).
   - **Every app**: "Every app (virtual NIC)", below.
6. Watch the split in tray > Status.

If the phone is not reachable, Status and the log say why, e.g. "192.168.43.20 is this PC's own address on Wi-Fi;
the phone is probably 192.168.43.1" or "... is not on any of this PC's networks".

## Virtual NIC (all apps)

Tray > **Virtual NIC (balance all apps)** adds a network adapter named **DualLink** (Wintun, run by tun2socks
in `dist\tun`). Two routes, `0.0.0.0/1` and `128.0.0.0/1`, send all IPv4 traffic into it. It goes into the same
balancer, so apps without proxy settings (games, Steam, git, curl, Windows Update) are spread over LAN + phone too.

- Needs admin: one UAC prompt each time it starts, unless DualLink already runs as admin (Start with Windows, below). Otherwise DualLink copies itself and `tun\` to `%LocalAppData%\DualLink\nic` and starts that copy elevated with `--virtual-nic` as a small helper, because admin processes can't see mapped or subst drive letters.
- Turning it off, exiting DualLink, or DualLink crashing removes the adapter and the routes. The helper watches
  DualLink, and tun2socks lives in a kill-on-close job. Routes are `store=active`, so a reboot clears them too.
- TCP is balanced per connection. UDP (DNS, QUIC, games, calls) always goes out over the LAN, through the
  proxy's SOCKS5 UDP ASSOCIATE.
- IPv4 only. While the virtual NIC runs, IPv6 is turned off on every adapter (`Disable-NetAdapterBinding
  ms_tcpip6`), so nothing can skip the balancer. It is turned back on when the NIC stops. The list of adapters it
  changed is kept in `%LocalAppData%\DualLink\nic\ipv6-disabled.txt`; if the helper was killed (crash, shutdown),
  IPv6 stays off until the next time the virtual NIC starts and stops. Turning the binding off briefly resets each
  adapter, so expect a 1-3 s drop when it starts and stops.
- The Direct link is pinned to the LAN adapter (IP_UNICAST_IF) and the phone is on-link, so DualLink's own
  connections never loop back into the virtual NIC.

## Start with Windows (no UAC prompts)

Tray > **Start with Windows** registers a Task Scheduler task, **DualLink**, that starts DualLink at sign-in with
"Run with highest privileges". You approve UAC once, when you turn it on. After that DualLink runs as
administrator, so these open with no prompt:

- the virtual NIC
- tray > **Terminal (Admin)**: Windows Terminal as admin, like Start's right-click menu (PowerShell if Terminal
  isn't installed)

Details:

- The task starts a copy in `C:\Program Files\DualLink` (the exe and `tun\`), not `dist\DualLink.exe`. A task
  that runs a file you can write to as admin, with no prompt, would let any program swap that file and get admin
  rights. Program Files can only be changed by admins. It also keeps working when `dist` is on a mapped drive.
- Starting `dist\DualLink.exe` while Start with Windows is on hands over: if the Program Files copy is older or
  the task is missing, it updates them (one UAC prompt). Then it starts the copy through the task (no prompt) and
  exits. If that fails, DualLink keeps running from `dist` and the tray says why. Exit the tray before running a
  new build, otherwise it only shows "already running".
- Because DualLink runs as admin, everything it opens does too, including the proxy PowerShell/cmd windows.
- Turning it off deletes the task and `C:\Program Files\DualLink`. If that copy is the one running, the folder
  stays until you delete it.
- If you had Start with Windows on in an older version (registry Run entry), the next start moves it to the task
  (one UAC prompt).

## How it works

- Local proxy on 127.0.0.1:7890, HTTP (CONNECT and plain) and SOCKS5 on the same port.
- Links: **Direct** (one per merged adapter) = socket bound to that adapter's IPv4 and pinned with IP_UNICAST_IF,
  so Windows can't send it another way even if another adapter has the lower metric; **Phone** = SOCKS5 to
  ProxyApp (hostname resolved on the phone), pinned to the adapter that reaches the phone.
- Weighted least-connections with round-robin ties; weights in Settings (0 disables a link).
- Failover: a broken link is benched with 5-60 s backoff, a health probe every 3 s brings it back.
- If the phone's address changes (re-plugged USB, new hotspot subnet), it is found again at the adapter gateways,
  and by a subnet scan at most every 2 minutes. Each search is logged (adapters, addresses tried, result).
- A LAN/private host that does not answer never takes a link down (only internet failures count).

## Limits

- One TCP connection never gets faster than its link. A single-connection download stays on one link; apps that
  open many connections (browsers, download managers, `aria2c -x`, parallel downloaders) spread over all links.
- Without the virtual NIC, only apps that use the proxy are balanced.
- Proxy mode: UDP only through SOCKS5 UDP ASSOCIATE, and always over the LAN (HTTP proxy clients fall back from QUIC to TCP).

## Build from source

Needs the .NET 10 SDK.


`./build.ps1` runs the tests and publishes `dist/DualLink.exe` (self-contained single file). It also downloads the
pinned, hash-checked tun2socks v2.7.0 + wintun 0.14.1 into `dist/tun` (cached in `.tools`; see THIRD-PARTY.txt). Tests also run on Linux:
`dotnet test tests/DualLink.Tests`.

## Project layout

- `src/DualLink.Core` - proxy, balancer, links, phone discovery (cross-platform, tested on Linux).
- `src/DualLink` - Windows tray app (WinForms), system proxy, virtual NIC helper.
- `tests/DualLink.Tests` - xunit tests.
- `tools/diagnose.ps1` - collects network diagnostics for troubleshooting.

## Third-party

See [THIRD-PARTY.txt](THIRD-PARTY.txt) (tun2socks, GPL-3.0, run as a separate process; Wintun).

## License

DualLink is dual licensed:

- **[MIT License](LICENSE)**: free for personal, open source and commercial use, with
  attribution and no warranty.
- **[Commercial License](COMMERCIAL-LICENSE.md)**: for use without attribution, with
  warranty, support or custom terms.

Third-party components keep their own licenses (see above). Contributions are accepted under the MIT License.
