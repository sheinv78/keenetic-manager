# Keenetic Manager

**English** · [Русский](README.ru.md)

![Keenetic Manager for Windows and Linux — a router with two traffic paths](assets/keenetic-manager.jpg)

Keenetic Manager is a Windows and Linux desktop app for managing IPv4 and DNS routes on Keenetic and Netcraze routers. Check which service networks use a VPN, choose an interface for a domain list or move routes to another tunnel. Review the commands in the change plan before applying route changes. Use the menu in the upper right to switch between English and Russian.

The app and configuration editor follow the system theme by default. Select the light or dark theme at the bottom of the sidebar or on the editor toolbar. Both windows share this setting and remember it after restart. Select **System theme** to resume automatic switching.

**[Release 0.7.1](https://github.com/sheinv78/keenetic-manager/releases/tag/v0.7.1)**

[Windows x64 installer](https://github.com/sheinv78/keenetic-manager/releases/download/v0.7.1/KeeneticManager-0.7.1-win-x64-setup.exe) · [Windows x64 ZIP](https://github.com/sheinv78/keenetic-manager/releases/download/v0.7.1/KeeneticManager-0.7.1-win-x64.zip) · [Debian and Ubuntu x64](https://github.com/sheinv78/keenetic-manager/releases/download/v0.7.1/keenetic-manager_0.7.1_amd64.deb)

All three packages include .NET. Download the matching `.sha256` file from the release page to verify your package.

**Upgrading to 0.7.1.** In version 0.4.1 or later, select **Updates → Check for app updates** and open the release page. Versions 0.3.0 and 0.4.0 only check RockBlack lists, so use the download links above. Quit the app, including the tray icon. On Windows, run the installer over the existing installation or extract the ZIP into a separate folder. On Debian or Ubuntu, install the new DEB using the command below. You can keep the previous installation in place during the upgrade.

[Windows setup](#windows-x64-installer) · [ZIP](#windows-x64-zip) · [Linux setup](#linux-x64-deb) · [Run from source](#run-from-source)

[Connect](#connect-to-a-router) · [Work offline](#work-offline) · [Routes](#inspect-and-edit-routes) · [Services](#route-a-service-through-an-interface) · [Updates](#updates-and-background-mode) · [DNS](#encrypted-dns) · [DNS routes](#dns-routes) · [Domain zones](#domain-zones) · [VPN](#move-routes-to-another-wireguard-tunnel) · [Optimization](#optimize-routes) · [Recovery](#recover-an-interrupted-plan)

## Check a service’s routes and choose a VPN

The screenshots show Keenetic Manager 0.7.0 with a simulated router and a sample catalog. In version 0.3.0, the **IPv4 rules** tab was called **Configured**.

Open **Router**, enter the address, username and password, then click **Connect** or press Enter in the password field.

### 1. Inspect the saved IPv4 rules

Open **Routes → IPv4 rules** and find Google. This group has one saved network, `192.0.2.80/29`. Changing the interface in this row affects only that network.

![IPv4 rules showing one saved Google network routed through Amsterdam](assets/routes-en.png)

### 2. Compare the full set of service networks

Open **Services**. On first launch the app tries to download the RockBlack catalog automatically. If the catalog is missing, click **Download RockBlack catalog**. Select Google.

The label above the routing buttons shows that your choice covers all three Google networks in the catalog. One already uses the tunnel. The other two use the direct default route, so the tile is orange. Each network is the same size. The 33.33% and 66.67% figures count IPv4 addresses. They do not measure traffic volume or confirm that a site is reachable.

![Google service details showing one network via Wireguard0 and two via ISP](assets/services-en.png)

### 3. Review the plan before applying it

Choose **Via tunnel** to send all three networks through Amsterdam. **Change plan** immediately shows the commands to add two routes for 16 addresses. The existing rule for `192.0.2.80/29` stays in place.

![Change plan with two commands to add routes for Google through Wireguard0](assets/plan-en.png)

Before your first change, back up the settings using **Configuration → Export configuration…**. Check the router address, exit and affected networks. You can still choose **Undo** or **Add another service**. **Confirm and apply to router** sends the commands. A route change affects every site using those IP addresses.

## Windows x64 installer

In PowerShell, run `Get-FileHash .\KeeneticManager-0.7.1-win-x64-setup.exe -Algorithm SHA256` and compare the result with the checksum in the `.sha256` file. For the ZIP, substitute the archive name.

Run `KeeneticManager-0.7.1-win-x64-setup.exe`. Setup adds a Start menu shortcut for the current user and offers an optional desktop shortcut. It includes .NET and requires no administrator privileges. Start the app manually after installation. Saved credentials may reconnect automatically.

Close the app before updating. If background mode is enabled, choose **Exit** from the tray menu. Run the new installer. If a portable copy starts at login, enable that option again in the installed app.

Uninstalling keeps profiles, history and credentials. To remove a profile’s password before uninstalling, clear **Save password in the system credential store** and save the profile. For a manual local connection, choose **Disconnect** in the active session.

To build the installer, use Windows x64, PowerShell 7.2 or later, the .NET 11 SDK and Inno Setup 6.5.2 or later with the Russian translation and run `pwsh -File packaging/build-windows.ps1 -Installer`. Use `-Compiler` to specify the path to ISCC.exe if needed. The installer, ZIP and SHA-256 files are written to `bin/releases`.

## Windows x64 ZIP

Extract the entire ZIP to a separate folder and run `KeeneticManager.Desktop.exe`. The .NET runtime is included. Saved credentials may reconnect automatically on normal startup. Run `.\KeeneticManager.Desktop.exe --check-startup` to open the pages in both languages with isolated settings and no router connection. Exit code 0 indicates success.

To create a local build, use Windows x64, PowerShell 7.2 or newer and the .NET 11 SDK. Run `pwsh -File packaging/build-windows.ps1` from the repository root. The script creates a ZIP and SHA-256 file under `bin/releases`, checks extracted files and tests startup. It keeps the verified folder next to the first archive. Rebuilding the same version replaces the archive and checksum and leaves the existing folder untouched.

## Linux x64 DEB

Place the package and its `.sha256` file in the same folder. In that folder, run `sha256sum -c keenetic-manager_0.7.1_amd64.deb.sha256`. If verification succeeds, run `sudo apt install ./keenetic-manager_0.7.1_amd64.deb`. Start **Keenetic Manager** from the application menu or run `keenetic-manager`. The .NET runtime is included. Run `keenetic-manager --check-startup` to check both interface languages without connecting to a router.

To build locally, run `bash packaging/build-linux.sh` from the repository root on Debian or Ubuntu amd64 with a graphical session (including WSLg), .NET 11 SDK, Python 3, dpkg and desktop-file-utils. The script validates the desktop entry, compares the extracted files and checks startup before writing the DEB and SHA-256 file to `bin/releases`.

## Build release packages on GitHub

Push a `release/<version>` branch or select **Actions → Release packages → Run workflow** for the desired branch. The workflow checks upgrades from the previous version on Windows and Ubuntu. After the checks pass, download both archives from **Artifacts**. They contain the installer, ZIP, DEB and SHA-256 files. Publish the release separately.

## Run from source

Install the .NET 11 SDK and run the following command from the project directory.

```sh
dotnet run --project src/KeeneticManager.Desktop
```

For Visual Studio Code, install Microsoft's C# extension, open the `keenetic-manager` folder and press **F5**. Select **Keenetic Manager** if prompted. This builds the Debug configuration and starts the app. To run the tests, use `dotnet test KeeneticManager.slnx`.

## Connect to a router

### Router profiles

1. Open **Router** and choose **+ Add router**. Enter a unique name, address and username. For a remote device, enable **Connect over the internet**.
2. Choose **Save profile**. The router appears under **My routers**. Each tile has **Edit** and **Delete** buttons. To sign in without a profile when a saved router is selected, choose **Manual entry**.
3. Enter the password and connect. If you enabled **Save password in the system credential store**, the app saves it after a successful login. Each profile has a separate credential. Changing the address, mode or username, opting out or deleting the profile clears its stored password.
4. To return to the last router, select **Connect to the last router on startup** under **My routers**. The app remembers the router after reading its settings successfully, including a connection made earlier in this session. On the next launch, it tries to sign in once with the saved password. Without a saved password, it opens the sign-in form. **Disconnect** pauses automatic sign-in until the next connection.

This option is off by default. When off, the app opens the starred profile selected using **Default router at startup** in the profile editor. With no starred profile, it checks for a saved manual local login. Choosing the last router keeps your star in place. If sign-in fails or you delete the last profile, the app will not switch to a different router.

Only one router can be connected at a time. A green tile marks the active router. Apply or undo any pending changes, then select another tile or choose **Switch router** for manual entry. The current session stays open until you choose **Connect**. If sign-in fails, you’ll need to reconnect to the previous router.

Service assignments come from the router. Each profile has its own custom network lists, which survive renaming. Previous lists remain available in manual mode. Confirm deletion on the tile to remove the profile and its saved password from this computer. The current session, router settings and list files remain intact.

### Remote connections

Local connections are the default. For a remote router, open **Router**, select **Connect over the internet** and enter the hostname or IP address with an optional port, for example `router.example.org:8443`. Use an existing Keenetic management endpoint that provides access to the router API. The app uses HTTPS with system certificate validation and no HTTP fallback. Paths, query parameters and credentials in the address are rejected.

For KeenDNS, leave remote access set to **HTTPS only**. The manager does not use Telnet or SSH. Use the router's own account.

Select **Connect**. The manager chooses how to sign in. If the router offers two methods but omits the parameters for the first, the manager checks the second method in a fresh session. You only enter your password once. This also works for automatic sign-in.

The manager can continue signing in this way over HTTPS or at the private IPv4 address of your local gateway. HTTP is unencrypted. Use it only on a trusted network.

If the router rejects sign-in, the manager stops without retrying your credentials. Expand **Details** to see technical information about the error.

- If **DNS could not resolve the router address**, compare the profile's host name with the browser address bar. The manager uses the system DNS resolver. Your browser may have its own DNS settings.
- A `GET /auth` challenge error means that the manager did not receive the sign-in parameters. Check the web interface address and port.
- With NDW2, an `HTTP 401` response to `POST /auth` means that sign-in failed. With NDW4, the first two `401` responses carry the sign-in parameters and the router's signature. If verification fails, the manager stops without retrying with NDW2.
- If the router returns `HTTP 401` while reading `startup-config`, check permission to read system files. In that case the manager keeps the saved password and pauses automatic sign-in.

**Recent addresses** lists up to ten successful manual remote connections without usernames or passwords. Select an address to sign in again or choose **Remove from list**. Manual remote connections require a password each time. To sign in to a remote router automatically at startup, save its password in a named profile and make it the default.

### Local connections

Open **Router**, enter the management address, username and password, then choose **Connect** or press Enter in the password field. **Find router** next to the address field checks the gateways on active network interfaces and tries local router names. Discovery checks HTTPS using the system certificate store, then tries HTTP if HTTPS is unavailable. It sends credentials only when you connect. HTTP sends traffic unencrypted and is intended for trusted local networks. For a custom management port, enter the full URL manually.

**Show** next to the password field reveals your entry until you connect. Changing the address, username or connection mode clears the password field. The status area shows the current step and, when the router reports the configuration size, download progress.

After signing in, open **Router** to see the address, username, last read time and route count. **Refresh data** reads both the running and saved configurations in the current session. If you have a plan, select **Compare configurations** to check it without writing any changes. Apply or undo pending changes before refreshing, switching routers or disconnecting.

If a read returns HTTP 401, the app tries to renew the session once and repeat the read. Concurrent requests share the same sign-in attempt. If it fails, open **Router** and sign in again. You can resume an unsubmitted plan after the app verifies the configuration. Use the same address, connection mode, profile and username. Configuration commands are never replayed automatically.

Manual local sign-in stores the password in the system credential store. When this login is selected for startup, the app tries once to reconnect and read a fresh snapshot. Pending commands require explicit approval. **Disconnect** or successfully opening a configuration file removes the saved manual local login. If the router is temporarily unreachable, choose **Connect** to retry. The saved password is scoped to the scheme, host, port and username. If the router rejects it, enter the new password.

Windows stores the password in the current user's Credential Manager. On Linux, automatic reconnection requires a Secret Service provider and the `secret-tool` utility (the `libsecret-tools` package on Debian and Ubuntu). Manual sign-in is available when the credential store is unavailable.

### If settings differ when you connect

Choose **Show differences** below the warning to inspect the last read. The app groups unmatched lines by command and shows the count and first line number in each snapshot. A changed entry counts on both sides. Device names, addresses and values stay hidden. For `known host`, the warning includes the number of known device entries in each snapshot.

If the app finds extra entries in the device list and client settings on a local connection, it reads both configurations again after one second. **Refresh data** also only reads the settings.

If the only difference is one new device and rules for its MAC address, you can start editing routes and checking for updates right away. Connecting, viewing, checking or canceling a plan does not save settings on the router. On the **Configuration** page, you can inspect the differences and save the current settings separately while the plan is empty.

The plan explains that once you confirm, the router will first save **all running settings**, including the new device and its rules. They remain saved even if the next step fails. The app backs up the previous `startup-config` locally, including private keys, and verifies the save before starting the plan. Avoid changing settings elsewhere until the operation finishes.

This preliminary save requires a private IPv4 address or HTTPS for local connections. For remote connections the app also verifies both configurations using a separate HTTPS connection to the same router. Fail-safe must be off for the preliminary save. If the save response is lost, check both configurations from the plan page. The app checks the journal and keeps the plan ready for your confirmation.

For `ip route`, the warning shows the number of static IPv4 routes in each snapshot. When one unmatched pair remains for a network, the app identifies differences in the gateway or interface, options and comments. It counts duplicate entries and ignores route order. For a default route of the form `ip route default <IPv4 gateway> <interface>`, the app accepts an unambiguous `rename` alias and the corresponding system interface name when the gateway matches.

Other differences still block writes. Check those settings in the web interface, then select **Refresh data**.

### Update KeeneticOS

The app checks for KeeneticOS updates in the background when you connect or refresh the router snapshot. Open **Updates → KeeneticOS** to see the result or choose **Check** to check again. The app skips the automatic check during journal recovery, when a plan is pending or when the configurations differ beyond a single new device and its rules. Installation requires matching configurations.

**Install update…** is available for a verified newer release on the current channel when the catalog selection matches the installed components in that catalog. Finish any pending operations and reconcile the configurations first.

The current firmware can report components absent from the update catalog. If the app can verify the entire catalog selection, it shows the number of components outside the catalog and lets you continue. It cannot verify whether those components will be retained. If the catalog selection would add or remove a component, review the selection in the web interface.

Check the address and version. Once you choose **Install and reboot**, the app saves a local configuration backup and requests a [KeeneticOS online update](https://support.keenetic.com/hero/kn-1012/en/16054-updating-os-online.html). Keep the router powered and connected to the internet during the update.

The app closes the old session after sending the request. The sign-in reminder means the result still needs verification. When the router is back online, select the same profile and choose **Connect**. The app checks the version and both configurations without repeating the installation.

### Work offline

You can use **Service catalog**, run a **DNS test** from your computer, open **Configuration** and check **Updates** while disconnected. VPN and domain zones become available after sign-in. Open a cached snapshot or file to view routes. You can also review a pending plan before reconnecting.

- **Saved routes.** In **Router**, select the same profile or enter the same address, mode and username you used for a manual connection. If a snapshot is available, choose **Open saved routes**. No password is required. This read-only copy contains route data only. To include the active table, open **Active** while connected and wait for it to load.
- **Configuration file.** Choose **Configuration → Open configuration…**, then open **Routes**. Successfully opening a file ends the current router session. You can analyze routes and preview changes. To apply changes, connect and rebuild the plan from the router snapshot. Opening a file leaves the router settings untouched.

**Configuration** displays the open file or the latest configuration read from the router, including nested commands and IPv6 routes. **Export configuration…** saves the original snapshot. The viewer masks known password and key fields. Editing and exporting reveal the full text.

### Configuration editor

![Dark editor theme with the interface outline and highlighted static routes](assets/editor-dark-en.png)

Choose **Configuration → Open editor** to edit a separate draft. Use the outline to jump to an interface or section. The controls beside the line numbers fold blocks and consecutive routes.

- **Ctrl+Space** opens suggestions. For example, after `ip route 192.0.2.0/24 `, select an interface from the current configuration and press **Tab** to insert its technical name. Hover over a recognized command for help.
- **Ctrl+F** opens search and **Ctrl+H** opens replacement. Both support regular expressions. The editor flags some invalid IPv4 addresses, masks and routes. Checks cover only part of the KeeneticOS syntax.
- **Compare** shows removed and added lines. **Mask secrets** opens a read-only view with known sensitive fields hidden. Toggle either button again to resume editing.
- **Ctrl+S** saves a full UTF-8 copy of the draft, including passwords and keys even when masking is enabled. Store it securely.

When connected with an empty plan, **Review route plan** lets you review additions, deletions and interface changes for simple global IPv4 routes. To add a route, specify a network and a declared interface without options. To change its interface, preserve the original flags and comment. Changes to the default route, nested commands or other unsupported lines block staging the entire set. You can still save the draft to a file. Review and confirm the plan separately before sending commands.

### Recover an interrupted plan

On the same computer, reopen the manager and select the same router address. A reminder on the sign-in screen indicates an unfinished operation in the local journal. Connect or choose **Refresh data** if already connected. The app checks the running and saved configurations against the journal. New writes are blocked until the review is complete.

For interrupted tunnel transfers (IPv4 and DNS lists) and changes to route exclusivity, the app opens the recovery plan when it can reconstruct the exact operation. It shows how many commands took effect and how many remain before saving. Choose an action and review the commands. Switching between previews sends nothing to the router.

- **Restore original rules** → **Confirm route rollback** undoes the verified changes without saving or rebooting.
- **Continue interrupted plan** → **Continue and save** rechecks both configurations, runs only the remaining commands and verifies the save. For transfers, the app also checks the destination tunnel and active IPv4 paths. If every change has already taken effect, only the save command remains.

![Interrupted plan with five commands applied and three DNS commands remaining before saving](assets/vpn-recovery-en.png)

Continuation is unavailable if the plan included a temporary probe route or the app cannot verify every remaining command. The app never repeats a save after a lost response.

- If both match the original or the verified target, the app reports the result without resending commands.
- If only rollback is available, choose **Review interrupted operation**, check the reverse commands and choose **Confirm route rollback**.
- If the configurations agree with each other but differ from the expected result, inspect the settings on the router. To keep them, choose **Close journal entry** in the recovery plan. This sends no configuration commands.
- If the configurations differ and the app cannot verify a safe rollback, inspect the router settings. If a save may still be in progress, wait for it to finish and refresh again.

A local SQLite journal per router address stores an operation ID and hashes of the configurations and route steps. It stores no configuration text, passwords or VPN keys.

## Inspect and edit routes

Open **Routes → IPv4 rules** and search by group name, network or interface. Click the group name to see all saved networks and their interfaces. To switch the entire group, click the current connection in the **Next hop** column and choose a provider or tunnel. Review and confirm the plan. Use **Active** to check the current path.

A group contains only the networks already assigned to a service or routes with the same comment. Switching YouTube leaves the separate Facebook+YouTube group on its current connection. If a shared network cannot be split safely, the app stops before staging any changes.

**All routes** opens the complete table, including unnamed routes. Files and offline snapshots open directly in this view. The table shows the outgoing interface, options and comment separately. In a narrow window, scroll horizontally to see all columns. **Repeats line** shows the line number of the first identical route. The tables default to **By service**. You can search configured routes, group by outgoing interface or comment, and sort by network, prefix length, outgoing interface or source line.

To change **exclusive routing** for multiple rules, choose **Select routes** and mark individual networks, a group or all visible rows. Group by next hop to select a single tunnel. Choose **Exclusive route…** (**Exclusive…** in compact view), then **Enable** or **Disable**. Each action shows how many rules will change. Review and confirm the plan.

Exclusive routing blocks traffic to the network when its interface is unavailable. Enabling sets `auto reject`. Disabling keeps `auto`. Interfaces and comments stay unchanged. Choose one rule per network through a configured interface with no gateway, metric or options other than `auto` or `auto reject`. Exclude the default route. The app removes and immediately re-adds each rule. Traffic may briefly stop or use another interface during replacement. Plans containing only these replacements default to batches of up to 16 command pairs per request.

**Active** shows the last IPv4 table read from the router, including the interface, gateway and metric. If no table has been loaded yet, opening the tab while connected retrieves it. The group heading shows the route count next to each service name. Routes with multiple services from the same source appear together under **Shared networks**. Select the **Services** button with the match count to see the list for that network. You can also group by interface or turn grouping off. Search by service, comment, network, interface or gateway. Switching tabs preserves your results, grouping and filter. Choose **Read again** to refresh the table.

Hover over the network to see where its name comes from. For example, “Blizzard” can be a comment on a saved route with the same network and exit. A comment alone does not assign a route to a service. For shared networks, select **Services** to see the details. Choose **Download RockBlack** to compare routes with the catalog. **RockBlack** indicates full address coverage and **RockBlack · partial** indicates an overlap with only part of the network. A network match cannot confirm which service uses the traffic.

When editing routes manually or comparing profiles, enable **Show all interfaces** to see the full list. The app decodes escaped UTF-8 in descriptions and aliases and shows the interface ID alongside the name. Hover over a long label to see it in full. Commands use only the interface ID.

Route tables, analysis, change descriptions and the DNS observation device list display UTF-8 text that the router encoded as `\xHH` sequences. Route searches accept both the readable text and the original spelling. The configuration view, exports and commands preserve the original text. Malformed escape sequences remain visible.

### Check the path to a host

Open **Routes → Check path**, enter a domain, an HTTP or HTTPS URL, or one IPv4 address, and press Enter or **Check**. Only the host of a URL is used. The check does not open the site or change router settings.

For a domain, the app requests IPv4 addresses using this computer’s DNS, then reads the router’s main IPv4 table again. Each result shows the outbound interface, matching networks, gateway and metric when available. The longest prefix wins. Metrics break ties when all are known. Ambiguous paths remain marked as such. Saved rules, DNS lists, exclusions and matching addresses in the router’s DNS cache are shown separately.

These results describe the IPv4 table at the time of the check. A browser using its own DNS or a device with its own policy may take a different path. Files only show saved rules. Offline snapshots can also show the last saved table. Use the site’s destination address, since the address a site displays to visitors usually identifies their Internet connection.

When a VPN route matches, select **Exclude from VPN…** and choose the domain or one IPv4 address.

- **Route directly…** prepares a rule for the selected ISP. DNS rules cover subdomains and require the router’s DNS. A /32 affects every site on that address and stays in place if the site changes IPs.
- **Exclude from rule** removes one address from the selected static route. For a wider network the app retains the other addresses in separate subnets. This requires an unambiguous rule without nested routes. Check the remaining path, which may still use a VPN.
- **Exclude from list** edits only the chosen DNS list. A parent domain or network match adds an exclusion. For the only entry, the VPN binding is removed and the list is kept.

Each action opens a plan for review. Review the commands before applying and run the check again after saving.

### Edit routes

Connect to the router and open **Routes → IPv4 rules → All routes**.

- To add a route, select an interface, enter an IPv4 host address or network in CIDR notation and choose **Add to plan**.
- To move or delete routes, choose **Select routes**. Select individual rows, a group or the entire filtered result. Choose **Plan removal** or select a destination interface and choose **Plan move**. **Finish selection** clears the checkmarks.

Open **Change plan** to review the router address and the commands for each network. You can remove individual items. **Confirm and apply to router** sends the approved commands over RCI in the current session. The app checks the running configuration before saving and reads back the result.

The app checks whether it can batch commands whenever you create or change a plan. It automatically selects **Send up to 32 IPv4 routes per request** for eligible additions or removals of multiple independent routes, including service plans. During optimization the app adds and verifies the aggregate routes before removing the originals in separate batches. It checks each batch before sending the next one and saves separately. Clear the checkbox to send one command per request.

When you connect or refresh, the app reads the running configuration and the saved file. The change plan uses the running configuration. If the firmware cannot provide it, you can still view the saved snapshot. Both configurations must pass verification before the app writes any changes.

If the router returns different settings at sign-in, a warning appears before you create a plan. You can copy the first difference with parameter values hidden. If a difference appears later, the session and plan stay open. Select **Compare configurations** on the **Change plan** or **Router** page to compare each response against the original snapshot from the same source without writing to the router. If settings have changed, cancel the outdated plan, refresh and prepare a new plan. The app repeats the check when you confirm the plan.

Edits support global routes with one rule per network and an outgoing interface declared in the snapshot. Moving a route preserves supported flags and a simple comment. Deleting a row removes the rule for its entire range, including any services that share it.

## Route a service through an interface

The app reads the Global directory of one [RockBlack](https://github.com/RockBlack-VPN/ip-address) ZIP snapshot as data. The catalog shows its service count, date and revision above the search box. **Refresh catalog** checks for changes. The accepted snapshot stays available across restarts and failed downloads.

Select **By IP address**, **By DNS**, or both on the service card. With both selected, the IPv4 networks and the domain list use the same exit in a single plan. Clearing a checkbox leaves those rules unchanged.

- **By IP address** is selected by default. It covers every network in the catalog or local profile. Without a profile, you can switch only the networks assigned to this service on the router.
- **By DNS** uses domains from the profile or a router list with the same name. When neither has domains, the app hides the checkbox and selects **By IP address**. To supply your own list, select **Enter domains…** and type one domain per line. This enables **By DNS**. Review the list before confirming. An exact match keeps the existing exclusions and route flags. If domains overlap other rules, review the lists under **DNS routes**. Clients must use the router’s DNS for these rules to work.

Choose **Via tunnel** or **Direct**. Direct uses the provider connection even when the default route uses a VPN. If several connections are available, pick one next to the button. A single connection is selected automatically.

In an IPv4-only plan, choose **Add another service** to adjust several services together. The app rebuilds the plan from the saved snapshot, combines compatible networks and preserves each service’s ranges. If two services require different exits for a shared range, the app shows the network and both assignments and leaves your previous plan intact.

Review the number of IPv4 addresses that would change exit and the other RockBlack profiles sharing them. The app compares the active IPv4 table with the proposed routes. The commands appear directly below the plan description. The app writes to the router only after you confirm.

Find route comments under **Routes → IPv4 rules → All routes**. A plain comment such as `!ChatGPT` does not create a service profile. The app checks coverage against the catalog networks.

Service tiles show the paths to service addresses in the routing table. Green means VPN, blue means direct, and orange means some addresses use the VPN while others go directly. Tiles stay gray while routes load or the path is unknown. The same colors apply to services without a separate rule. A dark outline marks the selected service.

In wide windows, the selected service stays on the right as you scroll through the catalog. In narrow windows, its settings appear below the tiles. The number of rows and columns adapts to the window size.

When connected, opening **Services** reads the router’s active IPv4 table. **IPv4 · Via VPN** means that all known addresses for the service use a VPN according to that table, even if the service has no dedicated rule. Select a service to see the percentage of its addresses using each path, including the default route. **IPv4 · Path unknown** indicates insufficient routing information. A **DNS** line appears only when a matching list has a route.

The **With DNS routes** filter shows services matching routed domain lists. **DNS** shows the configured exit for each list and how many domains match, accounting for subdomains and exclusions. For a profile without domains the app marks matches by list name separately. **IPv4** shows the path in the address table. A DNS rule may use a VPN even when the catalog addresses route directly.

**No separate rule** means that existing routes determine the path, including manual routes and rules shared with other services. **Remove service rule** removes the selected assignments. Removing a DNS route keeps the domain list on the router without an assigned exit. Choices marked **Planned** leave the current percentages unchanged until applied.

When at least one path is known, the service card shows **Via VPN** and **Direct** network lists just below the routing buttons.

Each row shows the exit. For example, if the first half of `192.0.2.0/24` goes through the VPN and the rest goes directly, the lists show `192.0.2.0/25` and `192.0.2.128/25` respectively. Both lists exclude addresses with unknown paths. Each heading counts the subnets after splitting.

Hover over the percentages to see the data source. Local files provide an estimate and cached tables show the last saved paths. Percentages count unique IPv4 addresses in the main table. They do not measure traffic volume or tunnel availability. Individual devices may use different routing policies.

The **All routes** table shows service assignments even offline. For unassigned routes, RockBlack shows full and partial matches separately. When the catalog is unavailable or no ranges match, the app uses text comments as labels. A shared route can appear in several groups. Selecting it affects the entire route and adds it to the plan once.

The app combines compatible networks automatically and splits them when you switch connections. Older comments such as `!Google` require an exact match for both the catalog name and the network. The app preserves service ranges in `!KM:` and `!KM2:` comments. If two services need the same address on different connections or a change would affect an unrelated manual rule, the app reports a conflict.

Replacing a route may briefly interrupt traffic. If a replacement, split or service route rebuild fails before saving, the app tries to restore the original rules while it can verify both the running and saved configurations. If connectivity drops or the save response is lost, [check the result](#recover-an-interrupted-plan) before retrying.

### Compare service routes

1. Connect to a router or open a configuration file. Go to **Updates → Compare service routes**.
2. Select a service with a loaded network list and choose an interface. Choose **Add or update assignment**. Repeat for other services as needed.
3. Choose **Compare with snapshot** to check coverage against configured routes. Select missing ranges and choose **Add selected ranges to plan**.
4. If only part of a network remains in the profile, select the binding and choose **Preview replacement prefixes**. Review the remaining subnets and their services. If there are no conflicts, choose **Add split to plan**.

An address match alone does not allow the app to remove an unrelated rule. Plans based on files are for preview only.

### Create and update a custom service

Under **Services**, choose **+ Create service**. For manual input, expand **Add IP addresses or networks**. Enter a name using letters A–Z, digits, hyphens or underscores. Enter domain names and IPv4 addresses or CIDR networks in separate fields, one item per line. Fill in at least one list. Use exact hostnames without wildcards, schemes or paths. Each preview supports up to 100 distinct domains.

Choose **Check and preview networks**. DNS lookups use the computer’s resolver even for a remote router. The preview lists each address with its domain names and identifies addresses covered by manual entries. Uncheck unwanted addresses, keeping at least one per domain. To remove an address covered by a manual network, edit the network itself. Repeat the preview after editing the inputs.

Choose **Save profile** to store the snapshot locally. To change the router, choose **Via tunnel** or **Direct**. Each route affects all sites sharing the address. Loading a saved profile does not repeat DNS queries. Choose **Use as a template** to create a copy under another name.

**Refresh addresses.** With an empty plan, select a custom service with domains. Expand **Addresses and domains**, choose **Load networks**, then **Check addresses using computer DNS**. Review the added (+) and removed (−) networks. Manual networks stay in place. Each domain needs at least one selected IPv4 address. **Update local snapshot** replaces the local profile and remembers excluded addresses. Older snapshots have no exclusion history, so review the checkboxes on the first refresh.

To update an existing service, choose its destination again. The app compares the saved routes with the new snapshot. Cancelling the plan keeps the new local snapshot available without further DNS queries.

**Import from a browser.** Under **+ Create service** → **Import from HAR or DNS log**, choose **Import domains from HAR** and open a HAR file up to 32 MiB. The builder groups HTTP, HTTPS, WS and WSS requests by hostname, displays request counts and skips IP literals and single-label names. Check the domains you want and choose **Add selected** to merge them with existing names. The app does not save the archive, paths, query parameters, headers or cookies. DNS lookups run only when you preview networks.

**Observe a device.** Connect with an empty plan. Under **Services** → **+ Create service** → **Import from HAR or DNS log** → **Find domains in a DNS log**, choose **List devices** and select an active client or enter its IP. Choose **Start observation**. When the countdown starts, open the app on the client. Collection stops after 10 seconds. Choose **Stop observation** to finish sooner. Select the relevant domains and add them to the service.

DNS debugging affects the entire router. Queries from other devices may remain in its system log. The builder displays only results for the selected IP. If debugging was already on, the app leaves it on. Otherwise it enables debugging temporarily without saving the configuration and verifies that debugging is off after stopping, including when closing the window.

If connectivity is lost, debugging may remain on beyond 10 seconds. After three unsuccessful attempts to disable it, the app warns you and blocks plan application. If cleanup fails while closing, the window stays open with a warning. Restore connectivity and choose **Retry restoration** or reconnect to the same address. The app keeps a local checksum of the original startup configuration for recovery. If it differs, the app does not issue the disable command. Check the debug state on the router in that case.

**Read without changing settings.** Under **+ Create service** → **Import from HAR or DNS log**, expand **Find domains in a DNS log** and choose **Read from router**. Select a client IP to review existing entries. To compare activity, take the first snapshot before launching the app. Launch it on the device and choose **Compare new queries**. Only later queries are shown, using the earlier snapshot as background. Start again if the initial log entry has been rotated out.

Each click reads a single system log snapshot using RCI. Read and compare leave diagnostic settings unchanged. Logs are not written to disk. The app recognizes paired ndnproxy domain and source messages with the same query ID and second, and dnsmasq queries. If the router does not record these messages, results may be empty. The [Ultra test results](ROADMAP.md) cover both enabled and disabled DNS debugging.

**Import a log file.** Record DNS queries while using the app. Optionally record another log for the same device with the app closed. In **+ Create service** → **Import from HAR or DNS log**, expand **Find domains in a DNS log**, choose **Open log** and select the client IP. Use **Compare with idle log** to open the second file.

Use UTF-8 files up to 8 MiB. The reader accepts dnsmasq query lines and simple unquoted tables, for example

```text
dnsmasq[123]: query[A] api.example.org from 192.0.2.7
192.0.2.7,api.example.org,A
```

Table columns are client IP, domain and optional query type, separated by commas, semicolons or tabs. Accepted types are A, AAAA and HTTPS or codes 1, 28 and 65. The builder uses the names and still resolves IPv4 addresses only.

Domains missing from the idle log for that IP appear first. Counts show queries. A match does not establish which app issued a query. Caches or app-specific DNS may hide names. Check the desired domains and choose **Add selected**. Switching clients clears the selection. File import runs locally without router access or DNS lookups. Only selected names enter the form. The log data is cleared after transfer or when leaving Services.

## Updates and background mode

When updates are available, the **Updates** menu item and the relevant cards are highlighted. Below the total count, the menu shows the available KeeneticOS and Keenetic Manager versions and the number of services with changes. The system tray tooltip shows the same summary. Each highlight clears independently.

**App updates.** Keenetic Manager checks GitHub for the latest stable release at startup and every six hours while running, including in the Windows system tray. When a new version is available, open **Updates** and choose **Get the update on GitHub** in the Keenetic Manager card. On the release page, download the package for your system and install it manually. If a check fails, the app retries in 30 minutes. Choose **Updates → Keenetic Manager → Check** to check at any time. These checks run independently of the list schedule and work without a router connection.

**Service lists.** By default the app checks the RockBlack catalog at startup. Choose **Updates → Service lists → Check** to check manually. Fetching the catalog from GitHub works without a router connection. The first valid snapshot becomes the baseline. Identical networks and domains advance the revision silently. Open **Updates** from the app or the Windows tray menu to review changed services. Brackets show intersecting routes, interfaces and owners from the current snapshot.

**Accept entire RockBlack revision locally** replaces the whole catalog after you complete or undo any open plan. Separate ZIP files retain the accepted and pending versions across restarts. Missing lists and incomplete downloads prevent replacement. To update the routes, choose **Via tunnel** or **Direct** again in **Services**. Router changes require separate approval.

Custom service checks are opt-in per router profile. They send saved names to the computer’s DNS server and respect excluded addresses. **Review service changes** reuses those answers. Until you save a snapshot, DNS results stay in memory.

Closing the window exits the app by default. To schedule checks, open **List settings and schedule** in the Service lists card and enable **Keep running in the system tray when closed or minimized**.

- **Windows.** Closing or minimizing hides the window in the tray. Use the tray menu to open the window, plan or updates, check lists or exit. Launching again restores the current window. **Start at Windows sign-in** is available when running the app executable. Disabling background mode also turns off login startup.
- **Linux.** Scheduled checks run while the app is open. Minimizing keeps the app on the taskbar and closing exits.

The default background interval is 24 hours. Change it or turn scheduling off. Missed checks after sleep run once. Failures retry after five minutes with increasing delays. Check times are shared across the app. Only the selected profile participates in custom service checks. No router changes are applied automatically.

## Encrypted DNS

On a local connection, the summary shows the protection mode, the number of plain DNS servers and whether interception is enabled. Encrypted servers appear to the right or below the summary in a narrow window. You can test the router’s response and check a server from your computer independently.

![Strict DNS mode with two DoH servers and transit DNS interception enabled](assets/dns-en.png)

Open **Encrypted DNS** to test a server without connecting to a router. For DoH enter an HTTPS URL with a path, without credentials or a query string. For DoT enter an IPv4 address, port (normally 853) and TLS server name. Avoid URLs containing secrets. Choose **Test from computer** to validate TLS and request an A record for `example.org`. DoH also checks the HTTP status and media type and rejects redirects.

Connect locally using a private router IPv4 address with the required [Keenetic component](https://support.keenetic.com/starter/kn-1121/en/25049-dot-and-doh-proxy-servers-for-dns-requests-encryption.html) already installed. The app does not install components or reboot the router.

**Test router DNS** requests an IPv4 address for `example.org` from the local router over TCP port 53, even when proxy diagnostics are unavailable. The router can reply from cache. This test does not change settings or verify direct access to every upstream from the computer.

Opening the page reads the running configuration and DNS proxy diagnostics. If the configuration differs from the snapshot, the page shows the current mode and blocks DNS changes until the mismatch is resolved. **Strict mode** means the proxy has only encrypted servers. **Mixed mode** means both encrypted and plain servers are available. **Unprotected** means only plain servers are available. The page reports an unknown mode when it cannot verify the server list. Interception and permission to learn DNS on an interface are shown separately. An interface can allow DNS without supplying a server.

**Enable strict mode** starts checks and applies changes without a second confirmation. Review the changes on the card before clicking. The app keeps all configured DoH and DoT servers. If there are none, the shortcut offers DoH at `https://1.1.1.1/dns-query`. In strict mode the card may offer **Disable plain DNS on connections** or **Apply protection with interception**. Both buttons also check and apply changes in one step. Finish or cancel any pending plan first.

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

On a local Keenetic already in strict mode, we observed DNS proxy counters without changing settings. Concurrent queries prevented us from attributing replies to the probes. We tested computer checks with local TLS servers and configuration changes and recovery on a simulator. Device compatibility needs separate verification. This workflow does not guarantee strict isolation across policies, cold starts or protection for clients using their own DNS. Missing diagnostics block changes.

## DNS routes

Open **Routes → DNS routes**. Press **Ctrl+F** and enter a domain or list name. Press Enter to open a single match. Use **All routes** to filter by interface or click a column heading to sort.

**To enable routing for an existing list**, click **No route** in the **Route** column, choose a VPN or provider and confirm the plan. The domains and exclusions stay in place.

The quick menu and editor offer the same outbound connections as IPv4 rules. If a list already uses another interface, the editor keeps it available for that list so you can edit domains without changing the route.

To switch interfaces, click the current connection and choose another one. The automatic and exclusive routing options stay in place. Select **No route** to remove the binding and keep the list.

![DNS routes showing five domains and one exclusion for ChatGPT through Amsterdam. Claude has no route.](assets/dns-workspace-en.png)

1. Click a list name to edit its domains. On wide screens, the editor opens alongside the table. Choose **+ New list** or **+ Add** on a narrow screen. If a domain search finds no matches, you can create a list directly from the search result.
2. Enter a list name and one entry per line. Subdomains are included automatically. IP addresses and CIDR networks are also accepted. Use the **Exclusions** tab to specify exceptions. Select a VPN or ISP interface. With automatic addition enabled, choose **Exclusive route** to block fallback when the interface is unavailable.
3. Choose **Add to plan**, or **Delete list** to remove the entire list and its route. Review the commands and confirm the plan. Switching interfaces briefly removes the old rule before installing the new one.

The lists come from the saved configuration. **Refresh IPs** reads address data from the router. If the router reports a separate cache for each connection policy, the app shows the default policy’s data. Zero is a reported count and a dash means the count is unavailable. Files support read-only inspection of configured lists.

The **DNS cache** tab groups addresses by domain and separates IPv4 from IPv6. To find a domain in a long list, click **Collapse all**, then click the domain name to show its addresses. Several domains can share an IP address. **Total** shows the router’s counts for the whole list.

Choose **Close** or press **Esc** to hide the editor. When the table is visible beside it, you can also click the selected list name again. The app asks before discarding unsaved edits.

Each plan in the editor changes one list. To switch all lists assigned to a VPN, choose **VPN connections → Transfer routes…**. Lists with multiple routes, an explicit gateway, other policy references or unknown settings are read-only. The app verifies the configuration after each command and after saving. Tested on a simulator. Check the [actual traffic path](https://support.keenetic.com/skipper/kn-1910/en/51150-dns-based-routes.html) from a client using the default policy and the router’s DNS.

### Move between IPv4 and DNS routes

- **Move to DNS.** On the **IPv4 rules** tab, click **Move to DNS** on a group or open **All routes → Select routes** and mark individual rows. Use the suggested name, enter a new one or choose a list with the same interface and flags. Click **Add to plan**. Individual DNS entries cannot store separate route comments.
- **Move to IPv4.** Open a list under **DNS routes** and select **Entries**. **Move to IPv4** appears when the list contains configured IPv4 addresses or networks. The number on the button shows how many. The list needs an assigned route before you can move them. The app uses the list name as a comment when valid. Domains, IPv6 entries and their exclusions stay in the list. If all entries move, the plan removes the empty list and its rule. DNS cache addresses never become static routes.

Routes must use one interface and the same `auto` and `reject` settings. Default routes, metrics, explicit gateways, managed service assignments, duplicates and overlapping IP exclusions block the move. Review the plan before applying it. The app adds and verifies the destination rules before removing the originals. Traffic paths may change for clients with custom policies.

## Domain zones

If the only active default exit already uses WireGuard covering all IPv4 addresses, open **Domain zones** to add an ISP exception such as `.ru`. The app selects a single tunnel or provider automatically. If the ISP is already the default, the page identifies that connection and explains why an exception is unavailable. Clients on the default policy must use [router DNS](https://support.keenetic.com/skipper/kn-1910/en/51150-dns-based-routes.html). The suffix includes deep subdomains. External resources use their own domain names.

Enter real hostnames inside and outside the zone, one per line. Confirm that the rule affects all default-policy clients and choose **Check and prepare plan**. Run this check from the intended network because the app uses computer DNS. Review the addresses, expected exits and commands. Repeat the preview if IP addresses change. A shared IP with different destinations, a static route covering a sample, overlapping zones or unrecognized DNS routes block the plan.

After approval the app creates a domain group and a DNS route. It verifies the running configuration and active IPv4 paths for the samples before saving. On verification failure it attempts to remove only its own changes in a known configuration state. After lost connectivity, reconnect and inspect both configurations. Remove saved rules from **DNS routes** or the router's web interface.

Tested on a simulator. Single-label support for `ru` needs device verification. DNS caches and encrypted DNS on clients may prevent validation. The checks do not establish actual client egress, IPv6 behavior or coverage of other sites sharing an IP. The default connection and VPN failover settings remain unchanged.

## Move routes to another WireGuard tunnel

In **VPN connections**, each tunnel has its own card with its name, interface ID, state, Internet access settings and route count. The cards appear in two columns on wide screens and one column in narrow windows.

Opening this page reads the current interface states. **Disabled** means the interface is off. **Offline** indicates a connectivity problem. If the router cannot report a state, the label identifies the saved snapshot as the source. When the current state differs from the saved one, check pending changes and refresh the snapshot before switching.

The count includes IPv4 routes and DNS lists considered for transfer. When the count is zero, the **No bindings** badge appears only if the snapshot has no other references to the tunnel and Internet access through it is not configured. A default route or a policy can still use a tunnel with a zero count.

In this example, London has three routes to move to Amsterdam. If both tunnels are already set up, [skip to choosing the direction](#choose-the-direction-and-review-the-plan).

![London and Amsterdam tunnel cards with Transfer routes next to Add tunnel](assets/vpn-cards-en.png)

### Import WireGuard and AmneziaWG profiles

If the interface address, peer key and endpoint match an existing tunnel, the app warns about the duplicate before creating a plan. This check also covers disabled tunnels.

Import uses the file name without the extension. For example, “London 2.conf” becomes “London 2”. Check the name in the plan before saving. The app omits the folder and replaces unsupported characters with spaces. If the file name contains no letters or digits, you can name the tunnel after import.

1. Select **+ Add tunnel**. The form is already open for the first tunnel. To activate the tunnel immediately, select the option to enable it after setup. By default, the new interface is created disabled.
2. Select **Add tunnel from file…** and open a client `.conf` with one IPv4 interface address and one peer. You can omit the address mask, use multiple `DNS` lines and set `PersistentKeepalive = off`. The importer accepts IPv4 networks in `AllowedIPs`, an endpoint address or hostname with a port, `MTU`, `ListenPort`, `PresharedKey` and `PersistentKeepalive`. IPv6 in `Address` or `AllowedIPs`, scripts and unknown fields stop the import. The error identifies the line, field and reason.
3. Check the interface name and priority in **Change plan**. **Use for accessing the Internet** is checked. The app picks an unused priority and warns if the new tunnel could become the default connection. Review connection priorities on the router, especially if automatic failover is enabled.
4. DNS servers from the file appear only in the preview. When local diagnostics confirm strict DNS mode, the app also disables DNS servers on the new interface. If diagnostics are unavailable, it skips this additional restriction. DNS settings on existing connections stay unchanged.
5. Choose **Confirm and apply to router**. Until then you can cancel the import as one item. The plan and progress messages hide private and preshared keys and the contents of packets I1–I5.

AmneziaWG profiles can include Jc, Jmin, Jmax, S1–S4, H1–H4 numbers or ranges, and I1–I5 packets with `b`, `r`, `rc`, `rd` and `t` tags. Extended parameters require [KeeneticOS 5.1](https://support.keenetic.com/carrier/kn-1721/en/100607-os-5-1.html) or [NDMS 5.1](https://support.netcraze.ru/speedster/nc-3013/en/100616-os-5-1.html) or later. The app checks the firmware version before creating the interface. Import and switching have been tested on a simulator.

### Resume or cancel an interrupted import

You can cancel before applying the plan without changing the router. If the router rejects a command or verification finds a mismatch, the app checks the journal in the same session. If the session has ended, reconnect to the same router from the same computer and user account. Open **VPN connections** and check the new disabled tunnel on the **Finish tunnel import** card.

The router may exclude the new tunnel from some Internet access policies. In that case, the recovery card and the save plan show how many policies exclude the tunnel. Saving preserves these exclusions.

If the import reached the save step and the result is still unknown, click **Refresh data**. The check never resends changes. Canceling and saving again stay blocked while the running and saved configurations differ. Once the save is confirmed, the tunnel appears on a regular VPN card.

- **Verify against file…** — select the original `.conf`. If the router only created an empty disabled interface, the app checks the address and peer public key against the import journal. Review the endpoint and other settings in the **Continue tunnel setup** plan. Once you confirm, the app configures the existing interface and saves it disabled. If the tunnel is already configured and all visible settings match the file, the only command in the plan is `system configuration save`. The router may hide secret keys. Only approve a tunnel you recognize.
- **Cancel import** — check the interface ID in the plan. **Remove unsaved tunnel** removes that interface from the running configuration without saving or restarting. **Keep tunnel** returns to the card without making changes. Imports from older versions require the original file because their journal does not identify the operation type.

The app checks both configurations again before applying the plan. Unrelated changes block the operation. After cancellation the app verifies that the original settings are back.

### Manage a tunnel

After saving, the app reads back the configuration and shows a card for the new tunnel. Enable it before transferring routes.

Choose **Set name** on an unnamed tunnel’s card or **Rename** to change an existing name. Enter a name, select **Add to plan** and confirm. The app changes only the interface description on the router. The tunnel stays in its current state and retains its routes.

On a WireGuard or AmneziaWG card, **Enable tunnel** and **Disable tunnel** open a separate plan. Check the interface name and confirm. Disabling a tunnel may interrupt router access or redirect traffic. Static routes keep their assigned interfaces. The enabled state reflects the router configuration. Test peer connectivity separately. Switching is unavailable if the configured state is ambiguous.

If the save reply is lost, the app checks the running and saved configurations against the journal. Keep the tunnel switch as it is. If disconnected, reconnect to the same router. Click **Refresh data** if the result is still unconfirmed. Switching a tunnel does not start the Fail-safe timer.

### Transfer using startup-config

In **Connect over the internet** mode, open **Transfer routes…** and select **Replace startup-config and reboot the router** to reduce the number of requests for a large transfer. Leave this option unchecked to use commands. Local connections always use commands.

Review the direction and plan. After you select **Replace file and reboot**, the app checks the running and saved configurations, backs up the original file and changes only the interface references in the planned IPv4 routes and DNS list bindings. It reads back the uploaded file and checks it against the plan before requesting a reboot. If the new settings are already active, the app skips the reboot.

**The connection will drop during the reboot.** [Fail-safe mode](https://support.keenetic.com/hero/kn-1012/en/26242-fail-safe-configuration-mode.html) cannot recover the overwritten file. Arrange on-site access in case you need to [restore the backup](https://support.keenetic.com/hero/kn-1011/en/22355-restoring-router-settings-from-a-backup-configuration-file.html). If you lose the reply, avoid saving settings or repeating the transfer. Reconnect to the same router for a journal check. The app never falls back to commands automatically.

Before a file replacement or a KeeneticOS update, the app shows the backup folder. On Windows this is `%LOCALAPPDATA%\KeeneticManager\router-address.txt.backups`. **Backups can contain private keys and passwords in plain text.** Keep these files private and restrict access to the folder.

### Choose the direction and review the plan

The wizard includes manual and service IPv4 static routes and global DNS list routes still assigned to the source tunnel. The default route and DNS resolver settings stay unchanged. For individual networks use **Routes**. The wizard shows the same states as the tunnel cards.

With at least two tunnels, choose **Transfer routes…** next to **+ Add tunnel** above the cards. Choose the source under **From** and the destination under **To**. If only one tunnel has routes, it is preselected as the source. With two tunnels, choosing one fills in the other field automatically. The arrow below the lists shows the direction. The button between the lists reverses it.

**If you already moved the IPv4 routes**, choose the same direction again. Check that both IPv4 counts are zero and the source shows the remaining DNS routes. The plan will only switch the outgoing interface for those lists. If any IPv4 routes remain on the source tunnel, the wizard includes them in the same plan. You can leave all previously transferred routes in place.

![Step 1. Two service routes and one manual route will move from London to Amsterdam](assets/vpn-transfer-en.png)

The wizard defaults to batches of up to **32** IPv4 routes on the local network and **128** over the internet. Under **Advanced settings** → **Routes per batch**, choose 16, 32, 64, 128 or **All at once**. Larger batches require fewer requests. The wizard shows how many networks can have both rules simultaneously. With 1,499 routes and a batch size of 32, at most 32 networks will have both rules at once. Disconnecting a VPN does not reduce the request size. The wizard leaves both tunnels in their current states. With **All at once** the router temporarily holds both old and new rules for every selected network. If the request is too large or times out, verify the current state before trying a smaller batch. Clear **Transfer IPv4 in batches** to send individual commands.

Use **Compare configurations** to check the plan before applying it. For remote transfers the app also checks active IPv4 routes, the destination tunnel status and fail-safe mode. This does not start the countdown. Each remote read of the running configuration can take up to 60 seconds. If a check fails, the app identifies the step and the reason. You can check the same plan again after resolving the issue.

Use **Back** at the top of the window or press **Esc** to return from the plan to the selected tunnels, then to the cards. Going back clears the preview and keeps the selected direction and batch size for editing. Choose **Prepare transfer plan** to check the selection again. Routes only change after confirmation.

Select **Prepare transfer plan**. The app reads the destination interface and WireGuard peer status from Keenetic. When connected, the plan opens without a ping or a temporary route. If the router reports that the destination is offline, wait for it to connect and try again. The source tunnel can be offline.

A network containing the old VPN server address moves with the other routes. If a network contains the configured IPv4 address of the new VPN server, the router must report an independent path to it. A management address overlap, insufficient AllowedIPs or a route conflict blocks the entire plan and identifies the affected network.

Only when firmware does not report the connection status does the app offer a ping check. Choose a reachable IPv4 address covered by the destination tunnel’s AllowedIPs. If it already uses that tunnel, select **Test connection and prepare plan**. Otherwise you can opt into a temporary route to an unused public IPv4 address outside local networks. This requires connecting to the router by IP. All traffic to that address uses the destination tunnel during each check. The app adds the temporary /32 only after confirmation and removes it after each check.

![Step 2. Three pairs of route commands, a back button and a separate option to cancel the entire transfer](assets/vpn-plan-en.png)

If a command goes unconfirmed, the plan shows which step stopped and why. For an individual command, the wizard identifies the network or DNS list and, when available, the command’s position in the batch and the router’s numeric code. If the response count differs from the command count, the wizard shows both counts. In that case the order of responses cannot reliably identify the affected network.

If adding or removing an IPv4 batch fails, the app shows the batch number and the number of routes verified before the failure. This count excludes any partial changes in the last request and any subsequent rollback. If verification or recovery also fails, both errors and available HTTP status codes remain visible. Reconnect to the same router profile to check the journal. Wait for this check before retrying, saving settings manually or replacing `startup-config`.

The second step shows the direction, route count and command pair for each network and DNS list. If a list has multiple bindings or unsupported options, the wizard identifies the list and stops the entire transfer before any writes. **Cancel transfer** cancels the entire plan. After confirmation the app reads the connection status again. For each IPv4 batch it sends one request to add the new rules, verifies the running and saved configurations and checks the destination tunnel again using peer status or an approved ping. If the check fails, the original rules for that batch stay in place. If it succeeds, the app sends a second request to remove the old rules, checks both configurations again and verifies the active paths of all networks moved so far. The progress bar tracks these checks.

After the IPv4 routes, the app switches one DNS list at a time. It checks connectivity to the destination, removes the old binding and adds the new one. It verifies both configurations after each command. The rule may briefly stop taking effect between the two commands. Domains, addresses, exclusions and the `auto` and `reject` options stay intact. The app rechecks connectivity and paths before saving the result, then verifies both the configuration and active paths after saving. No reboot is requested.

If the router applies only part of a batch or the response is lost before saving, the app reads the configuration again and attempts to undo only the confirmed changes. Recovery is not guaranteed after concurrent edits, lost connectivity or a missing save response. After an interruption, reconnect and [review the recovery options](#recover-an-interrupted-plan). Clear **Restore in batches** to restore one command at a time. Wait for verification to finish even if the app offers to close afterwards. Moving IPv4 routes in batches and then switching the remaining DNS lists was tested on a router. Recovery after an interrupted transfer was tested on a simulator. Traffic may be interrupted briefly.

When connecting by hostname, check the path to the server's IP separately. The old tunnel remains available if you need to move the routes back. [Keenetic CLI reference for interface-bound ping](https://storage.googleapis.com/docs.help.keenetic.com/cli/4.1/en/cli_manual_kn-2410.pdf#page=663) · [WireGuard configuration example](https://support.keenetic.com/explorer-4g/kn-4910/en/43358-connecting-three-local-networks-via-wireguard-vpn.html)

### Command-based transfers and tunnel removal over KeenDNS

If the `running-config` read times out after the final save request, the app checks the remaining fail-safe time. When enough time remains, it reads both configurations once more over a new HTTPS connection. It does not replay the transfer or save commands. A mismatch or a second timeout leaves the transfer in the journal.

If you see **“The plan is active”** after reconnecting, do not repeat the transfer. If connectivity works and no one else changed settings, choose **Confirm save…**, check the router address and select **Save on router**. The first button only opens a preview. The second rechecks both configurations and the timer. The app then sends a single fail-safe confirmation and verifies the result. Reconnecting on its own never confirms a save.

If you have already saved the settings in the [fail-safe prompt](https://support.keenetic.com/hero/kn-1012/en/26242-fail-safe-configuration-mode.html) or the confirmation reply was lost, refresh router data in the app. If too little time remains for the check, use the web prompt while it is still visible. Review any unrelated changes first.

In **Connect over the internet** mode the manager checks [Keenetic fail-safe mode](https://support.keenetic.com/hero/kn-1012/en/26242-fail-safe-configuration-mode.html) for route transfers and tunnel removal. Transfers leave the WAN and both tunnels online. If the router cannot report the protection state or a countdown is already running, the app stops before starting a new plan.

Once you confirm, the manager checks both configurations, enables a five-minute timer if needed and requests a save of the unchanged settings. It waits for a verified countdown before changing rules and extends the timer between verified steps when necessary. Before committing the changes it checks access to the same address over a new HTTPS connection and verifies the settings again. After successful verification it turns off the timer only if it enabled it. A pre-existing timer keeps its original interval.

If the reply to the command enabling fail-safe mode is lost, the app does not repeat the command. If the router responds again, the app can check both configurations and the timer in the same session. Once it confirms the original settings and no active countdown, it returns to the VPN list. Choose **Transfer routes…** and review the new plan. If the check could not finish, reconnect to the same router and wait for the journal review.

If **all management sessions** lose connectivity, the router may reboot with the last saved configuration when the timer expires. Other open sessions can prevent rollback. After an interruption reconnect to the same address, check fail-safe mode and review the journal. The mode may remain enabled after a crash. Have backup access for the first trial. Enabling the timer, starting the countdown without changes, confirming and restoring the original mode were tested locally on KeeneticOS 5.02.C.3.0-0. Remote transfers and connection failures were tested on a simulator.

### Remove the old tunnel

After a successful transfer the plan offers **Delete previous tunnel…** when there are no remaining references and the old tunnel is not configured for Internet access. The button opens a separate plan. Make sure remote access does not depend on the tunnel before confirming.

If the only references are exclusions such as `no permit global Wireguard1`, you can delete the tunnel from its card. The plan shows the number of exclusions. The app sends no separate commands to edit policies. Before saving, it checks that the router removed the tunnel and its exclusions and left all other rules intact. A rule such as `permit global Wireguard1`, a route or any other binding still blocks deletion.

During deletion the plan shows the current step and elapsed time. On a remote connection the first save starts the Fail-safe timer with the original settings. The second saves the result of the deletion. Wait for the final checks and the return to **VPN connections**.

Move or remove the tunnel’s routes and check other references. Choose **Delete…** on its card and verify the name and interface ID in the plan. **Keep tunnel** discards the plan without changing the router. Once you confirm **Delete tunnel**, the app automatically disables the interface if enabled, checks that it is down, removes that tunnel’s settings and keys, and saves the result. Restoring them requires the original file or a backup.

## Optimize routes

Open **Routes → Optimize**. The app reads active routes and shows how many rules can be removed in total and per interface. Select **Add to plan** to review the changes. The app writes to the router only after you confirm the plan.

The app combines adjacent networks without gaps and removes redundant nested rules when their settings can be preserved. It compares the winning route before and after the proposed changes on each IPv4 interval between route boundaries. The interface, gateway and metric must match. More specific exceptions and service ranges are preserved. A nested rule without a comment can be removed when the covering rule has the same path. The covering rule keeps its comment. Adjacent rules with different comments stay separate. If the live table changes unexpectedly, execution stops. If this happens before saving, the app tries to restore the original routes while it can verify both configurations.

### Detailed checks

To inspect a configuration file or view source lines, choose **Detailed checks** and select a check.

Use **Back** below the heading or press **Esc** to return one step. For example, go from a duplicate preview back to **Analysis**, then to **Detailed checks** and **Optimize**. Returning from analysis to the nested route report preserves the candidate filter. Returning to analysis leaves the preview in the plan. Choose **Undo** in the plan to remove it.

- **Adjacent routes** finds networks that form a single IPv4 prefix without gaps. Options and comments must match. Service-owned entries and occupied target prefixes are excluded. Files support preview only. Connect to stage one group in a separate plan. The app adds the covering rule first and verifies active paths throughout the range before removing the originals and again before saving.
- **Nested routes** shows the closest covering prefix in the same table, excluding the default route. When connected, the app compares exits, gateways and metrics and checks for intermediate prefixes. **Candidates only** shows compatible rules without service ownership. If only the covering route has a comment, separate confirmation is required. Select rows and choose **Simulate and add to plan**. You can undo a row or cancel the entire cleanup. The check does not simulate VPN failure.
- **Analyze all routes** opens the **Analysis** tab. Compare interfaces, metrics and policies for identical networks. A higher metric in the same table can indicate a backup route. For an exact duplicate, choose **Preview duplicate** to see the original and repeated lines in the plan. Removing a single duplicate from the router is unavailable. Choose **Undo** on each duplicate preview before applying other changes.

Separate adjacent route merges and nested route cleanups do not roll back automatically on failure. Reload the configuration and check active routes before proceeding.

### Route comments

Open **Routes → Optimize → Detailed checks** to label routes that have no comment. When viewing a configuration file, the report is read-only.

1. Under **Detailed checks**, choose **Suggest comments from RockBlack**. The app uses the loaded catalog or fetches it from GitHub, then compares unlabeled routes locally. It shows coverage, address counts and matching prefixes for each service. A comment does not assign a service.

2. When connected, choose **Add to plan** in a row to keep the full suggestion, including combined labels such as `Microsoft + xbox`. For multiple routes, check individual rows or choose **Select all**, then **Add selected to plan**. Only eligible suggestions have checkboxes. Choose **Edit comment…** to pick a single service or enter up to 96 characters.

   ![Two exact matches for 4.16.0.0/20 and one of 280 eligible suggestions selected](assets/comments-en.png)

   The second row is checked in the screenshot. **Add selected to plan (1)** at the top adds only that row. **Add to plan** in the first row adds only the first network. Use **Back** or **Esc** to return from the plan with the second row still checked.

   **Select all** includes eligible rows outside the visible area. Partial matches keep the “partial” label. If a combined suggestion exceeds 96 characters, shorten it manually. The app never truncates suggestions automatically.

3. If no service matches, select **Review comment**. For a public IPv4 range you can request RDAP and RIPEstat data explicitly. The button shows the first address of the range, which is sent to both sources. The report shows the lookup time, registered block, BGP prefix and originating autonomous systems. Complete results stay in memory for 30 minutes. Partial registration coverage leaves the suggestion blank.

4. Review and confirm the plan. You can undo individual items before applying. Writes require one global rule per network via a known interface with no options, `auto` or `auto reject`. Default routes are excluded. Removing and adding the rule back can briefly interrupt traffic.

## Roadmap and prototype

The [roadmap](ROADMAP.md) lists available features, field tests and next steps. Route splitting and rollback after a lost response were tested on a Keenetic router. A two-stage transfer of IPv4 routes followed by the remaining DNS routes was also tested on hardware. Tests for VPN failure and recovery after restarting the app used a simulator.

Open the [interactive prototype](design/workspace.html) locally in a browser to try the workflows with sample data. Enable Google and inspect the merged networks in the plan, explore sample DNS requests or try importing a configuration. The prototype runs without a router. Its screens and commands may differ from the desktop app.

See the [architecture and implementation plan (Russian)](ARCHITECTURE.md) for details and acceptance criteria.

## License

Keenetic Manager is distributed under the [Apache License 2.0](LICENSE).

## Version history and documentation

After a UI change, [regenerate the screenshots in both languages](ARCHITECTURE.md#снимки-интерфейса-для-readme) and check the captions and commands against the new images.

The [changelog (Russian)](CHANGELOG.md) tracks work in progress and published versions. Each release has a version tag such as `v1.2.3` and a GitHub Release with installers.

When features, supported platforms, installation or first-run behavior change, update both README translations in the same pull request. Record user-visible changes in the unreleased section of the changelog. At release time, move them under the dated version number and check the installer links in the README.

Publish each GitHub release in two separate sections, one in Russian and one in English. Keep both summaries visible. Each section links to the same downloads with localized labels, the corresponding guide, a list of changes and test results. Detailed history can be collapsed separately in each language.
