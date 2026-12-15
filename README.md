# Keenetic Manager

**English** · [Русский](README.ru.md)

![Keenetic Manager for Windows and Linux — a router with two traffic paths](assets/keenetic-manager.jpg)

Keenetic Manager is a Windows and Linux desktop app for managing routes on Keenetic and Netcraze routers. You can inspect a large IPv4 routing table, assign services to a VPN and move routes when you change tunnels. The app builds a plan from a snapshot of your router, shows the commands for each change and asks you to approve them before sending them. The interface is available in English and Russian.

**[Preview release 0.1.0](https://github.com/sheinv78/keenetic-manager/releases/tag/v0.1.0)**

[Windows x64 installer](https://github.com/sheinv78/keenetic-manager/releases/download/v0.1.0/KeeneticManager-0.1.0-win-x64-setup.exe) · [Windows x64 ZIP](https://github.com/sheinv78/keenetic-manager/releases/download/v0.1.0/KeeneticManager-0.1.0-win-x64.zip) · [Debian and Ubuntu x64](https://github.com/sheinv78/keenetic-manager/releases/download/v0.1.0/keenetic-manager_0.1.0_amd64.deb)

SHA-256 checksums for each file are available on the release page.

## Windows x64 installer

Run `KeeneticManager-0.1.0-win-x64-setup.exe`. Setup adds a Start menu shortcut for the current user and offers an optional desktop shortcut. It includes .NET and requires no administrator privileges. Start the app manually after installation. Saved credentials may reconnect automatically.

Before updating, exit from the tray menu and run the new installer. If a portable copy starts at login, enable that option again in the installed app. Uninstalling from Installed apps keeps profiles, history and credentials. To remove saved passwords, forget them in the app first.

The welcome and completion pages use the cover from this README. The build embeds the artwork in the installer.

To build the installer, install Inno Setup 6.5.2 or later with the Russian translation and run `pwsh -File packaging/build-windows.ps1 -Installer`. Use `-Compiler` to specify the path to ISCC.exe if needed. The installer, ZIP and SHA-256 files are written to `bin/releases`.

## Windows x64 ZIP

Extract the entire ZIP to a separate folder and run `KeeneticManager.Desktop.exe`. The .NET runtime is included. Saved credentials may reconnect automatically on normal startup. Run `.\KeeneticManager.Desktop.exe --check-startup` to open the pages in both languages with isolated settings and no router connection. Exit code 0 indicates success.

To create a local build, use Windows x64, PowerShell 7.2 or newer and the .NET 11 SDK. Run `pwsh -File packaging/build-windows.ps1` from the repository root. The script creates a ZIP and SHA-256 file under `bin/releases`, checks extracted files and tests startup. It keeps the verified folder next to the first archive. Rebuilding the same version replaces the archive and checksum and leaves the existing folder untouched.

## Linux x64 DEB

From the folder containing the package, run `sha256sum -c keenetic-manager_0.1.0_amd64.deb.sha256` and `sudo apt install ./keenetic-manager_0.1.0_amd64.deb`. Start **Keenetic Manager** from the application menu or run `keenetic-manager`. The .NET runtime is included. Run `keenetic-manager --check-startup` to check both interface languages without connecting to a router.

To build locally, run `bash packaging/build-linux.sh` from the repository root on Debian or Ubuntu amd64 with a graphical session (including WSLg), .NET 11 SDK, Python 3, dpkg and desktop-file-utils. The script validates the desktop entry, compares the extracted files and checks startup before writing the DEB and SHA-256 file to `bin/releases`.

## Run from source

Install the .NET 11 SDK. From the project directory, run:

```sh
dotnet run --project src/KeeneticManager.Desktop
```

For Visual Studio Code, install Microsoft's C# extension, open the `keenetic-manager` folder and press **F5**. Select **Keenetic Manager** if prompted. This builds the Debug configuration and starts the app. To run the tests, use `dotnet test KeeneticManager.slnx`.

The first installer release is planned for Windows x64 and Debian/Ubuntu x64 after testing on those platforms. Router writes have been tested against a simulator. Compatibility with individual KeeneticOS and NDMS firmware versions still needs testing on hardware.

## Connect to a router

### Router profiles

1. Open **Router** and choose **+ Add router**. Enter a unique name, address and username. For a remote device, enable **Connect over the internet**.
2. Choose **Save profile**. The router appears under **My routers**. Each tile has **Edit** and **Delete** buttons. To sign in without a profile when a saved router is selected, choose **Manual entry**.
3. Enter the password and connect. If you enabled **Save password in the system credential store**, the app saves it after a successful login. Each profile has a separate credential. Changing the address, mode or username, opting out or deleting the profile clears its stored password.
4. Mark one profile as the default to select it on startup. A star identifies it in the list. Save its password to sign in automatically. Disconnecting pauses automatic login until the next connection. With no default profile, the previous manual local reconnect behavior applies.

Only one router can be connected at a time. A green tile marks the active router. Selecting another tile fills the form and keeps the current session open. When you choose **Connect**, the app closes the previous session before signing in to the new router. If sign-in fails, you'll need to reconnect to the previous router. Apply or undo pending changes before switching.

Service assignments come from the router. Each profile has its own custom network lists, which survive renaming. Previous lists remain available in manual mode. Confirm deletion on the tile to remove the profile and its saved password from this computer. The current session, router settings and list files remain intact.

### Remote connections

Local connections are the default. For a remote router, open **Router**, select **Connect over the internet** and enter the hostname or IP address with an optional port, for example `router.example.org:8443`. Use an existing Keenetic management endpoint that provides access to the router API. The app uses HTTPS with system certificate validation and no HTTP fallback. Paths, query parameters and credentials in the address are rejected.

The app remembers up to ten successful remote addresses without usernames or passwords. Select an address to sign in again or choose **Remove from list**. Manual remote connections require a password each time. Named profiles can optionally save it. The sidebar shows the active router. Switching modes only changes the sign-in form until you connect. Restarting the app returns to the usual local connection.

### Local connections

Open **Router**, enter the management address, username and password, then choose **Connect** or press Enter in the password field. **Find router** next to the address field checks the gateways on active network interfaces and tries local router names. Discovery checks HTTPS using the system certificate store, then tries HTTP if HTTPS is unavailable. It sends credentials only when you connect. HTTP sends traffic unencrypted and is intended for trusted local networks. For a custom management port, enter the full URL manually.

**Show** next to the password field reveals your entry until you connect. The status area shows the current step and, when the router reports the configuration size, download progress.

After signing in, open **Router** to see the address, username, last read time and route count. **Refresh data** reads the configuration using the current session. If it expires, the sign-in form returns. Apply or undo pending changes before refreshing, switching routers or disconnecting.

If a read returns HTTP 401, the app tries to renew the session once and repeat the read. Concurrent requests share the same sign-in attempt. If it fails, open **Router** and sign in again. You can resume an unsubmitted plan on the same router with the same account after the configuration is verified. Configuration commands are never replayed automatically.

For manual local connections without a default profile, closing the window while connected lets the app reconnect once on the next launch and read a fresh snapshot. Pending commands require explicit approval. **Disconnect** or successfully opening a configuration file ends automatic reconnection for that session. If the router is temporarily unreachable, choose **Connect** to retry. The saved password is scoped to the scheme, host, port and username. If the router rejects it, enter the new password.

Windows stores the password in the current user's Credential Manager. On Linux, automatic reconnection requires a Secret Service provider and the `secret-tool` utility (the `libsecret-tools` package on Debian and Ubuntu). Manual sign-in is available when the credential store is unavailable.

## Recover an interrupted plan

Reconnect to the same router address and refresh the data. The app compares the saved and running configurations. If both match the original or the confirmed target, the app reports the result without resending commands. If the plan stopped before saving and the route changes match the beginning of the plan exactly, open the recovery plan and review each command. Only confirmation sends the commands. Recovery does not save or reboot the router.

If saving may still be in progress, refresh again. For unrelated changes or an incomplete DNS, zone or VPN import, check the router interface. New writes are blocked until the two configurations agree or you complete a verified recovery. A local SQLite journal per router address stores an operation ID and hashes of the configurations and route steps. It stores no configuration text, passwords or VPN keys.

## Inspect and edit routes

When connected, open **Routes → Configured** to find a group by name and see its current connection. Choose **Direct** to use your provider or **Switch tunnel** (**Via tunnel** for a direct connection). If multiple connections are available, choose one by name. Review and confirm the plan.

A group contains only the networks already assigned to a service or routes with the same comment. Switching YouTube leaves the separate Facebook+YouTube group on its current connection. If a shared network cannot be split safely, the app stops before staging any changes.

**All routes** opens the complete table, including unnamed routes. Files and offline snapshots open directly in this view. The table shows the outgoing interface, options and comment separately. In a narrow window, scroll horizontally to see all columns. **Repeats line** shows the line number of the first identical route. The tables default to **By service**. You can search configured routes, group by outgoing interface or comment, and sort by network, prefix length, outgoing interface or source line.

**Active** reads the connected router's current IPv4 table, including the interface, gateway and metric. The group heading shows the route count next to each service name. Routes with multiple services from the same source appear together under **Shared networks**. Select the **Services** button with the match count to see the list for that network. Search includes all service names. You can also group by interface or turn grouping off. Search by service, comment, network, interface or gateway. Switching tabs preserves your results, grouping and filter. Use the refresh button to read the table again.

Hover over the network to see where its name comes from. For example, “Blizzard” can be a comment on a saved route with the same network and exit. A comment alone does not assign a route to a service. For shared networks, select **Services** to see the details. Choose **Download RockBlack** to compare routes with the catalog. **RockBlack** indicates full address coverage and **RockBlack · partial** indicates an overlap with only part of the network. A network match cannot confirm which service uses the traffic.

When editing routes manually or comparing profiles, enable **Show all interfaces** to see the full list. The app decodes escaped UTF-8 in descriptions and aliases and shows the interface ID alongside the name. Hover over a long label to see it in full. Commands use only the interface ID.

Route tables, analysis, change descriptions and the DNS observation device list display UTF-8 text that the router encoded as `\xHH` sequences. Route searches accept both the readable text and the original spelling. The configuration view, exports and commands preserve the original text. Malformed escape sequences remain visible.

- To add a route, select an interface, enter an IPv4 host address or a network in CIDR notation, then add it to the plan.
- To move or delete routes, choose **Configured → All routes → Select routes**. Select individual rows, a group or the entire filtered result. Stage the deletion or pick the destination interface and stage the move. **Finish selection** clears the checkmarks.
- Open **Change plan** to review the router address and the commands for each network. You can remove individual items. **Confirm and apply to router** sends the approved commands over RCI in the current session. The app checks the running configuration before saving and reads back the result.

Edits support global routes with one rule per network and an outgoing interface declared in the snapshot. Moving a route preserves supported flags and a simple comment. Deleting a row removes the rule for its entire range, including any services that share it.

Open **Configuration** to see the latest router snapshot or a local file immediately. You can export the text, which may contain passwords and VPN keys. Local files can be inspected offline. Nested commands and IPv6 routes appear in the raw configuration.

## Route a service through an interface

In **Services**, choose **Download RockBlack catalog**, search by service name and select its tile. The app reads the Global directory of one [RockBlack](https://github.com/RockBlack-VPN/ip-address) ZIP snapshot as data. The catalog shows its date and revision, IPv4 network counts and informational domain counts. **Refresh catalog** checks for changes. The accepted snapshot stays available across restarts and failed downloads.

![Services showing VPN, direct and mixed routes with the network details open](assets/services-en.png)

*Sample data. Two of the three equally sized Google networks use the VPN and the third uses the direct connection.*

Choose **Via tunnel** or **Direct**. Direct uses the provider connection even when the default route uses a VPN. If several connections are available, pick one next to the button. A single connection is selected automatically.

Choose **Add another service** to adjust several services in one plan. The app rebuilds the plan from the saved snapshot, combines compatible networks and preserves each service’s ranges. If two services require different exits for a shared range, the app shows the network and both assignments and leaves your previous plan intact.

Review the number of IPv4 addresses that would change exit and the other RockBlack profiles sharing them. The app compares the active IPv4 table with the proposed routes. Expand **View changes** to see the commands. The app writes to the router only after you confirm.

Find route comments under **Routes → Configured → All routes**. A plain comment such as `!ChatGPT` does not create a service profile. The app checks coverage against the catalog networks.

Service tiles show how traffic is routed. Green means VPN, blue means direct, and orange means some addresses use the VPN while others go directly. Tiles stay gray while routes load or the path is unknown. The same colors apply to services without a separate rule. A dark outline marks the selected service.

In wide windows, the selected service stays on the right as you scroll through the catalog. In narrow windows, its settings appear below the tiles. The number of rows and columns adapts to the window size.

Opening **Services** reads the router’s active IPv4 table. Tiles show **Via VPN**, **Direct**, or **VPN and direct**. Select a service to see the percentage of its addresses using each path, including the default route. **Path unknown** indicates insufficient routing information.

**No separate rule** means that existing routes determine the path, including manual routes and rules shared with other services. Choose **Remove service rule** to remove the assignment while preserving ranges used by other services. Choices marked **Planned** leave the current percentages unchanged until applied.

**Details** opens by default and stays collapsed across service changes if you close it. Networks are grouped under **Via VPN** and **Direct**. Each row shows the exit. For example, if the first half of `192.0.2.0/24` goes through the VPN and the rest goes directly, the lists show `192.0.2.0/25` and `192.0.2.128/25` respectively. Both lists exclude addresses with unknown paths. Each heading counts the subnets after splitting.

Open **List updates → Compare service routes** to compare selected services with configured routes. A network match alone does not allow the app to remove a route. Local files provide an estimate and cached tables show the last saved paths. Percentages count unique IPv4 addresses in the main table. They do not measure traffic volume or tunnel availability. Individual devices may use different routing policies.

The **All routes** table shows service assignments even offline. For unassigned routes, RockBlack shows full and partial matches separately. When the catalog is unavailable or no ranges match, the app uses text comments as labels. A shared route can appear in several groups. Selecting it affects the entire route and adds it to the plan once.

Under **Services**, choose **Create service**. For manual input, expand **Add IP addresses or networks**. Enter a name using letters A–Z, digits, hyphens or underscores. Enter domain names and IPv4 addresses or CIDR networks in separate fields, one item per line. Either list can be empty. Use exact hostnames without wildcards, schemes or paths. Each preview supports up to 100 distinct domains.

Choose **Check and preview networks**. DNS lookups use the computer’s resolver even for a remote router. The preview lists each address with its domain names and identifies addresses covered by manual entries. Uncheck unwanted addresses, keeping at least one per domain. To remove an address covered by a manual network, edit the network itself. Repeat the preview after editing the inputs.

Choose **Save profile** to store the snapshot locally. To change the router, choose **Via tunnel** or **Direct**. Each route affects all sites sharing the address. Loading a saved profile does not repeat DNS queries. Choose **Use as a template** to create a copy under another name.

**Refresh addresses.** With an empty plan, expand **Addresses and domains**, load a custom profile containing domains and choose **Check addresses using computer DNS**. Review the added (+) and removed (−) networks. Manual networks stay in place. Each domain needs at least one selected IPv4 address. **Update local snapshot** replaces the local profile and remembers excluded addresses. Older snapshots have no exclusion history, so review the checkboxes on the first refresh.

To update an existing service, choose its destination again. The app compares the saved routes with the new snapshot. Cancelling the plan keeps the new local snapshot available without further DNS queries.

**Import from a browser.** Under **Create service** → **Import from HAR or DNS log**, choose **Import domains from HAR** and open a HAR file up to 32 MiB. The builder groups HTTP, HTTPS, WS and WSS requests by hostname, displays request counts and skips IP literals and single-label names. Check the domains you want and choose **Add selected** to merge them with existing names. The app does not save the archive, paths, query parameters, headers or cookies. DNS lookups run only when you preview networks.

**Observe a device.** Connect with an empty plan. Under **Services** → **Create service** → **Import from HAR or DNS log** → **Find domains in a DNS log**, choose **List devices** and select an active client or enter its IP. Choose **Start observation**, wait for the countdown, open the app on that client and choose **Stop observation**. The timer stops collection after 10 seconds. Select the relevant domains and add them to the service.

DNS debugging affects the entire router. Queries from other devices may remain in its system log. The builder displays only results for the selected IP. If debugging was already on, the app leaves it on. Otherwise it enables debugging temporarily without saving the configuration and verifies that debugging is off after stopping, including when closing the window.

If connectivity is lost, debugging may remain on beyond 10 seconds. After three unsuccessful attempts to disable it, the app warns you and blocks plan application. If cleanup fails while closing, the window stays open with a warning. Restore connectivity and choose **Retry restoration** or reconnect to the same address. The app keeps a local checksum of the original startup configuration for recovery. If it differs, the app does not issue the disable command. Check the debug state on the router in that case.

**Read without changing settings.** Under **Create service** → **Import from HAR or DNS log**, expand **Find domains in a DNS log** and choose **Read from router**. Select a client IP to review existing entries. To compare activity, take the first snapshot before launching the app. Launch it on the device and choose **Compare new queries**. Only later queries are shown, using the earlier snapshot as background. Start again if the initial log entry has been rotated out.

Each click reads a single system log snapshot using RCI. Read and compare leave diagnostic settings unchanged. Logs are not written to disk. It recognizes paired ndnproxy domain and source messages with the same query ID and second, and dnsmasq queries. If the router does not record these messages, results may be empty. Reading and comparing snapshots was verified on an Ultra (NC-1812) running `5.02.C.1.0-1`. With DNS debugging off, the sampled log contained no domain and client IP pairs. With debugging briefly enabled during a hardware test, the app recognized one client query and excluded two loopback queries.

**Import a log file.** Record DNS queries while using the app. Optionally record another log for the same device with the app closed. In **Create service** → **Import from HAR or DNS log**, expand **Find domains in a DNS log**, choose **Open log** and select the client IP. Use **Compare with idle log** to open the second file.

Use UTF-8 files up to 8 MiB. The reader accepts dnsmasq query lines and simple unquoted tables, for example

```text
dnsmasq[123]: query[A] api.example.org from 192.0.2.7
192.0.2.7,api.example.org,A
```

Table columns are client IP, domain and optional query type, separated by commas, semicolons or tabs. Accepted types are A, AAAA and HTTPS or codes 1, 28 and 65. The builder uses the names and still resolves IPv4 addresses only.

Domains missing from the idle log for that IP appear first. Counts show queries. A match does not establish which app issued a query. Caches or app-specific DNS may hide names. Check the desired domains and choose **Add selected**. Switching clients clears the selection. File import runs locally without router access or DNS lookups. Only selected names enter the form. The log data is cleared after transfer or when leaving Services.

The app combines compatible networks automatically and splits them when you switch connections. Older comments such as `!Google` require an exact match for both the catalog name and the network. The app preserves service ranges in `!KM:` and `!KM2:` comments. If two services need the same address on different connections or a change would affect an unrelated manual rule, the app reports a conflict.

Replacing a route can briefly interrupt traffic. If the configuration or active routes differ from the plan, processing stops. Commands already sent may remain in the running configuration. Read the router configuration again before continuing.

## List updates and background mode

Choose **List updates → Check now** to fetch RockBlack from GitHub without a router connection. The first valid snapshot becomes the baseline. Identical networks and domains advance the revision silently. Open the in-app notification or tray menu to review changed services. Brackets show intersecting routes, interfaces and owners from the current snapshot.

**Accept entire RockBlack revision locally** replaces the whole catalog after you complete or undo any open plan. Separate ZIP files retain the accepted and pending versions across restarts. Missing lists and incomplete downloads prevent replacement. To update the routes, choose **Via tunnel** or **Direct** again in **Services**. Router changes require separate approval.

Custom service checks are opt-in per router profile. They send saved names to the computer’s DNS server and respect excluded addresses. **Review service changes** reuses those answers. Until you save a snapshot, DNS results stay in memory.

Closing the window exits by default. In Windows, enable background mode to hide the window in the system tray when minimized or closed. The tray opens the window, plan or changes, checks lists and exits the app. Launching again restores the current window. Login startup is a separate option for the Windows executable. Disabling background mode also turns off login startup. On Linux the scheduler works while the window is open. Minimizing keeps the app on the taskbar and closing exits.

The default background interval is 24 hours. Change it or turn scheduling off. Missed checks after sleep run once. Failures retry after five minutes with increasing delays. Check times are shared across the app. Only the selected profile participates in custom service checks. No router changes are applied automatically.

## Encrypted DNS

Open **Encrypted DNS** to test a server without connecting to a router. For DoH enter an HTTPS URL with a path, without credentials or a query string. For DoT enter an IPv4 address, port (normally 853) and TLS server name. Avoid URLs containing secrets. Choose **Test from computer** to validate TLS and request an A record for `example.org`. DoH also checks the HTTP status and media type and rejects redirects.

Connect locally using a private router IPv4 address with the required [Keenetic component](https://support.keenetic.com/starter/kn-1121/en/25049-dot-and-doh-proxy-servers-for-dns-requests-encryption.html) already installed. The app does not install components or reboot the router.

**Test router DNS** requests an IPv4 address for `example.org` from the local router over TCP port 53, even when proxy diagnostics are unavailable. The router can reply from cache. This test does not change settings or verify direct access to every upstream from the computer.

Opening the page reads the running configuration and DNS proxy diagnostics. If the configuration differs from the snapshot, the page shows the current mode and blocks DNS changes until the mismatch is resolved. **Strict mode** means the proxy has only encrypted servers. **Mixed mode** means both encrypted and plain servers are available. **Unprotected** means only plain servers are available. The page reports an unknown mode when it cannot verify the server list. Interception and permission to learn DNS on an interface are shown separately. An interface can allow DNS without supplying a server.

**Enable strict mode** starts checks and applies changes without a second confirmation. Review the changes on the card before clicking. The app keeps all configured DoH and DoT servers. If there are none, the shortcut offers DoH at `https://1.1.1.1/dns-query`. In strict mode you can still disable plain DNS on connections or turn on interception. Finish or cancel any pending plan first.

When strict mode is fully configured, **Test a server from this computer (optional)** checks the direct connection to the selected server. A TCP connection timeout occurs before the certificate check or DNS query. If the test fails, choose **Test router DNS** next to the result. The router uses its own settings and may reply from cache. This reply cannot confirm that a particular DoH or DoT server is reachable.

When setup is available, expand **Manual setup and plan preview** to choose a server or review commands before writing. **Disable plain DNS on external connections** is selected by default on local routers. With this option use an IPv4 URL for DoH or an IPv4 address and certificate name for DoT. The form suggests the first configured DoT or IPv4 DoH server with path `/dns-query`. If none are configured, it suggests `https://1.1.1.1/dns-query`. You can enter another configured server manually. After the computer test, choose **Check diagnostics and prepare plan**. The manual plan requires separate approval.

- For recognized external connections the app disables DNS learned through DHCP, IPCP, OpenVPN, IPsec or a mobile operator. For WireGuard, a tunnel address or an Internet connection priority alone does not trigger a command to disable DNS. The app still checks explicit `ip name-servers` settings and DNS servers bound to the interface. Automatic IPv6 DNS is disabled where enabled.
- Private and protected interfaces are excluded. Manual IPv4 and IPv6 servers are removed only when explicitly bound to a recognized external interface without a domain restriction. Global servers, ambiguous aliases, unsupported formats or conflicting filter profiles block staging.
- The system profile intercepts plain transit DNS requests. If the encrypted server goes offline, name resolution may stop. There is no automatic restoration of ISP DNS.

When strict mode and interception are already enabled, the shortcut to disable DNS learning on interfaces queries `example.org` through the router before the change and `example.net` afterwards. If the router replies from cache or receives concurrent requests and the encrypted servers stay the same, the app can try `example.com` once. It does not repeat configuration commands. If the counters have not changed yet, the app waits one second between reads and checks up to 12 more times. It only saves changes after confirming a fresh response.

Other setup operations test each encrypted server from the computer. The app verifies each change. Before saving, the proxy must list only the expected encrypted servers and its counters must confirm that the router forwarded the test query and received one reply from an upstream server. A cached reply alone is insufficient.

On failure the app attempts to undo its own steps in reverse order while the state remains recognizable. Once it verifies the original settings, the app clears the automatic plan and shows the cause on the encrypted DNS page. A manual plan stays open for review. After a connection loss inspect both running and saved settings. Repeat the check after adding a connection or changing DNS settings.

**Leaving strict mode.** Both options under **Advanced settings** open a plan and require **Confirm and apply to router**. The app never switches to plain DNS automatically when encrypted servers fail.

- **Restore previous DNS settings** reverses the last successful strict mode setup by this app. Pre-existing DoH, DoT and interception settings stay in place. The local restore point is scoped to the router profile and address. It stores changed DNS parameters and a checksum without passwords or the full configuration. Route changes are preserved. Other configuration changes block restoration.
- **Allow ISP DNS** also works when strict mode was configured manually. Select one recognized DHCP, PPPoE or mobile connection with DNS learning disabled. The app keeps encrypted servers, interception and VPN settings. The ISP may see plain DNS queries.

Recovery can proceed when an encrypted server is down. Before saving, the app checks for a reply through the router DNS proxy. Allowing ISP DNS also requires a plain server to appear in the proxy list. The reply can still come from an encrypted server. If verification fails, the app attempts to undo the changes. A successful return removes the local restore point.

Computer checks were tested with local TLS servers, configuration and recovery on a simulator. Device compatibility needs separate verification. This workflow does not guarantee strict isolation across policies, cold starts or protection for clients using their own DNS. Missing diagnostics block changes.

## Domain zones

If the only active default exit already uses WireGuard covering all IPv4 addresses, open **Domain zones** to add an ISP exception such as `.ru`. The app selects a single tunnel or provider automatically. If the ISP is already the default, the page identifies that connection and explains why an exception is unavailable. Clients on the default policy must use [router DNS](https://support.keenetic.com/skipper/kn-1910/en/51150-dns-based-routes.html). The suffix includes deep subdomains. External resources use their own domain names.

Enter real hostnames inside and outside the zone, one per line. Confirm that the rule affects all default-policy clients and choose **Check and prepare plan**. Run this check from the intended network because the app uses computer DNS. Review the addresses, expected exits and commands. Repeat the preview if IP addresses change. A shared IP with different destinations, a static route covering a sample, overlapping zones or unrecognized DNS routes block the plan.

After approval the app creates a domain group and a DNS route. It verifies the running configuration and active IPv4 paths for the samples before saving. On verification failure it attempts to remove only its own changes in a known configuration state. After lost connectivity, reconnect and inspect both configurations. Remove saved rules through the router's DNS-based routes page.

Tested on a simulator. Single-label support for `ru` needs device verification. DNS caches and encrypted DNS on clients may prevent validation. The checks do not establish actual client egress, IPv6 behavior or coverage of other sites sharing an IP. The default connection and VPN failover settings remain unchanged.

## Move routes to another WireGuard tunnel

Open **VPN connections**. With one WireGuard tunnel, the page shows its name and the option to add another tunnel. Route transfer controls appear once the router has at least two WireGuard tunnels.

1. To activate the tunnel immediately, select the option to enable it after setup. By default, the new interface is created disabled.
2. Choose **Add tunnel from file…** and select a client `.conf` with one IPv4 interface address and one peer. The importer supports IPv4 AllowedIPs, an endpoint address or hostname with a port, MTU, ListenPort, PresharedKey and PersistentKeepalive. Unsupported entries, including IPv6 and scripts, produce a file error.
3. Review the new interface name, activation setting and commands in **Change plan**. The preview masks the private and preshared keys and displays DNS entries for reference. Choose **Confirm and apply to router** to create the tunnel. Until then you can cancel the import as one item.

After saving, the app reads back the configuration. If another tunnel already exists, the new one appears in the **To** field. If you created it disabled, enable it in the router dashboard before testing connectivity. If the connection drops during import, some commands may already have run. Check the named interface in the router's running configuration before retrying.

Select the source tunnel under **From**. The app automatically selects the only other tunnel. If several destinations are available, select one under **To**. By default, the plan includes static IPv4 routes assigned to services. Select **Include manual routes on the current tunnel** to include manually configured routes through that interface. The default route keeps its existing destination. Select a service name to open its settings.

The suggested ping target is Google’s 8.8.8.8. A check requires your action and a route through the new tunnel. ICMP may be blocked. You can enter another IPv4 address reachable through the new tunnel that answers ping, such as the remote peer's tunnel address. The most specific active route to that host must use the new interface. Choose **Test tunnel and prepare plan**. The router sends a ping through the selected interface. The app checks that the destination peer's AllowedIPs cover the networks to be moved and shows the commands. It repeats the connectivity check after approval, immediately before writing. If this preflight probe fails, you can retry the plan.

Use a separate plan for the transfer. For each network the app adds the new route, verifies that both rules exist in the running configuration, removes the old rule and checks the active interface. Before saving, it checks the control host again and verifies all transferred paths. After saving, it verifies the configuration and active paths. No reboot is requested.

On failure before saving, the app attempts to restore rules in reverse order while the running and saved configurations match the expected states. Recovery is not guaranteed after concurrent edits, lost connectivity, app shutdown or a missing save response. Reconnect and inspect both configurations before retrying. Temporary coexistence of both routes and failure recovery have been tested on a simulator. Traffic may be interrupted briefly.

The transfer checks for ranges that include known IPv4 management or VPN endpoint addresses. When connecting by hostname, check the path to the server's IP separately. The old tunnel remains available if you need to move the routes back. [Keenetic CLI reference for interface-bound ping](https://storage.googleapis.com/docs.help.keenetic.com/cli/4.1/en/cli_manual_kn-2410.pdf#page=663) · [WireGuard configuration example](https://support.keenetic.com/explorer-4g/kn-4910/en/43358-connecting-three-local-networks-via-wireguard-vpn.html)

## Roadmap and prototype

The [full project roadmap](ROADMAP.md) covers all eleven application sections, the implementation order, hardware checks and release criteria.

### Optimize routes

Open **Routes → Optimize**. The app reads active routes and shows how many rules can be removed in total and per interface. Select **Add to plan** to review the changes. The app writes to the router only after you confirm the plan.

The app combines adjacent networks without gaps and removes redundant nested rules when their settings can be preserved. It compares the winning route before and after the proposed changes on each IPv4 interval between route boundaries. The interface, gateway and metric must match. More specific exceptions and service ranges are preserved. A nested rule without a comment can be removed when the covering rule has the same path. The covering rule keeps its comment. Adjacent rules with different comments stay separate. If the live table changes unexpectedly, execution stops. Commands already sent may remain in the running configuration.

For local files or source lines, select **Detailed checks**. The read-only report groups matching IPv4 prefixes. A higher explicit metric within the same table indicates a possible backup. The report does not test failover.

- [x] **Adjacent routes** finds networks that form one IPv4 prefix without gaps. Files support preview only. Connect to check active paths and stage one group in a separate plan. Options and comments must match. Service-owned entries and occupied target prefixes are excluded. After approval, the app adds the covering rule first and verifies active paths throughout the range before removing the originals and again before saving. If interrupted, reload the configuration before proceeding because issued commands may remain active.
- [x] **Nested routes** shows the closest covering prefix in the same table, excluding the default route. When connected, the app reads the active table on demand, compares exits, gateways and metrics, and checks for intermediate prefixes. **Candidates only** keeps matching options and comments without service ownership. Review labels found only on the covering route separately. Select rows and choose **Simulate and add to plan**. Routes with a label only on the covering prefix require separate confirmation. The plan shows the surviving prefixes and compares paths across active IPv4 address intervals. VPN failure is not simulated. Undo a row to recalculate the plan or cancel the entire cleanup before applying. After each removal the app checks the running configuration and active paths. A mismatch stops processing without automatically rolling back earlier commands.
- [x] Identify exact duplicates and show their source lines. When a network has multiple exits, show the interfaces, metrics and routing policy so the user can recognize a backup route.
- [x] **Suggest comments from RockBlack** uses the entire loaded catalog or fetches it from GitHub. If several services match, choose one or type a label. The app compares unlabeled routes locally and shows coverage, address counts and matching prefixes for each service. Services may overlap. Copying a suggestion does not subscribe to a service.
- [x] Select **Review comment**. If no service matches a public IPv4 range, request RDAP and RIPEstat data explicitly. The button shows the first address of the range, which is sent to both sources. The report shows the lookup time, registered block, BGP prefix and originating autonomous systems. Complete results stay in memory for 30 minutes. Partial registration coverage leaves the suggestion blank.
- [x] Edit the comment and add it to the plan. Return to the report to add more entries or undo individual items before applying. Writes require one global rule per network via a known interface with no options, `auto` or `auto reject`. Default routes are excluded. Removing and adding the rule back can briefly interrupt traffic.
- [ ] Offer duplicate removal only when the intended rule can be preserved.

Test with a snapshot that contains an exact duplicate, a backup route and the same prefix in a different routing policy. After a comments-only change, the networks and exits should match the original snapshot, and a second analysis should recognize the saved comments. See the [implementation plan (Russian)](ARCHITECTURE.md) for the full acceptance criteria.

### Try the prototype

To explore the design, open the [interactive prototype](design/workspace.html) locally in a browser. It uses demonstration data. Try enabling Google under Services and inspecting the plan to see two networks combined into one route. You can also try creating a service from domains, inspecting sample DNS requests, testing a backup resolver and restoring ISP DNS. The prototype includes full configuration import and export, grouping shared routes by service, and previews of commands and actions that still need firmware validation. The roadmap and acceptance criteria are in the [architecture and implementation plan (Russian)](ARCHITECTURE.md).

## License

Keenetic Manager is distributed under the [Apache License 2.0](LICENSE).

## Version history and documentation

The [changelog (Russian)](CHANGELOG.md) tracks work in progress and published versions. Each release has a version tag such as `v1.2.3` and a GitHub Release with installers.

When features, supported platforms, installation or first-run behavior change, update both README translations in the same pull request. Record user-visible changes in the changelog under **В разработке** (Unreleased). At release time, move them under the dated version number, publish the notes in GitHub Releases and check the installer links in the README.
