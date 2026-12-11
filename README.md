# Keenetic Manager

**English** · [Русский](README.ru.md)

<img src="src/KeeneticManager.Desktop/Assets/keenetic-manager.png" width="64" height="64" alt="Keenetic Manager">

Keenetic Manager is a Windows and Linux desktop app for managing routes on Keenetic and Netcraze routers. You can inspect a large IPv4 routing table, assign services to a VPN and move routes when you change tunnels. The app builds a plan from a snapshot of your router, shows the commands for each change and asks you to approve them before sending them. The interface is available in English and Russian.

## Run from source

Install the .NET 10 SDK. From the project directory, run:

```sh
dotnet run --project src/KeeneticManager.Desktop
```

For Visual Studio Code, install Microsoft's C# extension, open the `keenetic-manager` folder and press **F5**. Select **Keenetic Manager** if prompted. This builds the Debug configuration and starts the app. To run the tests, use `dotnet test KeeneticManager.slnx`.

The first installer release is planned for Windows x64 and Debian/Ubuntu x64 after testing on those platforms. Router writes have been tested against a simulator. Compatibility with individual KeeneticOS and NDMS firmware versions still needs testing on hardware.

## Connect to a router

Open **Router**, enter the management address, username and password, then choose **Connect** or press Enter in the password field. **Find router** checks the gateways on active network interfaces and tries local router names. Discovery checks HTTPS using the system certificate store, then tries HTTP if HTTPS is unavailable. It sends credentials only when you connect. HTTP sends traffic unencrypted and is intended for trusted local networks. For a custom management port, enter the full URL manually.

**Show password** reveals your entry until you connect. The status area shows the current step and, when the router reports the configuration size, download progress.

Closing the window while connected lets the app reconnect once on the next launch and read a fresh snapshot. Pending commands require explicit approval. **Disconnect** or successfully opening a configuration file ends automatic reconnection for that session. If the router is temporarily unreachable, choose **Connect** to retry. The saved password can also be used to refresh the snapshot. It is scoped to the scheme, host, port and username. If the router rejects it, enter the new password.

Windows stores the password in the current user's Credential Manager. On Linux, automatic reconnection requires a Secret Service provider and the `secret-tool` utility (the `libsecret-tools` package on Debian and Ubuntu). Manual sign-in is available when the credential store is unavailable.

## Inspect and edit routes

**Configured** shows static IPv4 routes from the saved router configuration or a local file. The table shows the outgoing interface, options and comment separately. You can search, group by outgoing interface or comment, and sort by network, prefix length, outgoing interface or source line.

**Active** reads the connected router's current IPv4 table, including the interface, gateway and metric. Search by network, interface or gateway, or group by interface. Switching tabs preserves your results and filter. Use the refresh button to read the table again.

- To add a route, select an interface, enter an IPv4 host address or a network in CIDR notation, then add it to the plan.
- To move or delete routes, choose **Select routes** on the **Configured** tab. Select individual rows, a group or the entire filtered result. Stage the deletion or pick the destination interface and stage the move. **Finish selection** clears the checkmarks.
- Open **Change plan** to review the router address and the commands for each network. You can remove individual items. **Confirm and apply to router** sends the approved commands over RCI in the current session. The app checks the running configuration before saving and reads back the result.

Edits support global routes with one rule per network and an outgoing interface declared in the snapshot. Moving a route preserves supported flags and a simple comment. Deleting a row removes the rule for its entire range, including any services that share it. To remove just one service's assignment, use **Services**.

Open **Configuration** to view or export the snapshot. The raw configuration can contain secrets and is hidden until you choose to show it. Local files can be inspected offline. Nested commands and IPv6 routes appear in the raw configuration.

## Route a service through an interface

In **Services**, select Google, Telegram or YouTube and choose **Load networks** to fetch its IPv4 list from RockBlack on GitHub. To define your own service, choose **Create an IPv4 profile**, enter a name and list one network or host per line. Saved profiles are available on this computer after restart. With the router connected, choose an interface and select **Add routes to plan**.

To disable a service, select the same service and interface and choose **Plan to disable**. The app uses the assignments on the router, so you can do this without downloading the list again. The page shows the current and planned route counts. Shared networks retain their other owners. When one service's network sits inside another's, the more specific rule lets you disable the broader range independently.

Assignments are stored in router comments such as `!KM:Google+Telegram`. To change owners, the plan removes the old rule and adds it back with the updated comment. The route may be briefly absent between those commands. Removing the last owner removes the rule. Manually configured routes that cover the service are preserved when disabling it. For older comments such as `!Google`, load the list and choose **Assign matching routes**, then review the proposed assignments. If several services need the same network, add them before disabling the first.

## Move routes to another WireGuard tunnel

If both tunnels are already configured, open **VPN connections** and select them. To create a tunnel from a client profile, connect to the router and open the same page.

1. To activate the tunnel immediately, select the option to enable it after setup. By default, the new interface is created disabled.
2. Choose **Import WireGuard file…** and select a client `.conf` with one IPv4 interface address and one peer. The importer supports IPv4 AllowedIPs, an endpoint address or hostname with a port, MTU, ListenPort, PresharedKey and PersistentKeepalive. Unsupported entries, including IPv6 and scripts, produce a file error.
3. Review the new interface name, activation setting and commands in **Change plan**. The preview masks the private and preshared keys and displays DNS entries for reference. Choose **Confirm and apply to router** to create the tunnel. Until then you can cancel the import as one item.

After saving, the app reads back the configuration and selects the new tunnel as the transfer destination. If you created it disabled, enable it in the router dashboard before testing connectivity. If the connection drops during import, some commands may already have run. Check the named interface in the router's running configuration before retrying.

Select the current and destination tunnels. By default, the plan includes static IPv4 routes assigned to services. Select **Include manual routes on the current tunnel** to include manually configured routes through that interface. The default route keeps its existing destination. Select a service name to open its settings.

Enter an IPv4 address reachable through the new tunnel that answers ping, such as the remote peer's tunnel address. The most specific active route to that host must use the new interface. Choose **Test tunnel and prepare plan**. The router sends a ping through the selected interface. The app checks that the destination peer's AllowedIPs cover the networks to be moved and shows the commands. It repeats the connectivity check after approval, immediately before writing. If the probe fails, you can retry the plan.

The transfer checks for ranges that include known IPv4 management or VPN endpoint addresses. When connecting by hostname, check the path to the server's IP separately. The old tunnel remains available if you need to move the routes back. [Keenetic CLI reference for interface-bound ping](https://storage.googleapis.com/docs.help.keenetic.com/cli/4.1/en/cli_manual_kn-2410.pdf#page=663) · [WireGuard configuration example](https://support.keenetic.com/explorer-4g/kn-4910/en/43358-connecting-three-local-networks-via-wireguard-vpn.html)

## Roadmap and prototype

| Area | Planned work |
|---|---|
| Route optimization | Review duplicates, conflicting destinations and suggested comments based on RockBlack lists and network registry data. |
| Secure DNS and domain routing | Test DoH or DoT from the computer and the router, switch to a backup or restore the ISP's DNS. Route a domain zone such as `.ru` directly while using a VPN as the default. Support depends on the router model and firmware. |
| List updates and preferences | Review differences before accepting a new service list. Enable scheduled checks and minimize to the system tray as an opt-in preference. |

### Next task — optimize existing routes

Start with a **Check existing routes** action on the Routes page. Use a local configuration file for the first scenario, then run the same analysis on a router snapshot.

- [ ] Identify exact duplicates and show their source lines. When a network has multiple exits, show the interfaces, metrics and routing policy so the user can recognize a backup route.
- [ ] Suggest comments for unlabeled routes using RockBlack. Show which services match and how much of the range each covers. For an unknown public network, let the user look up the registered owner of the address block.
- [ ] Add selected fixes to the change plan with their commands and explanations. Let the user apply comments alone or cancel individual items. Offer duplicate removal only when the intended rule can be preserved.

Test with a snapshot that contains an exact duplicate, a backup route and the same prefix in a different routing policy. After a comments-only change, the networks and exits should match the original snapshot, and a second analysis should recognize the saved comments. See the [implementation plan (Russian)](ARCHITECTURE.md) for the full acceptance criteria.

### Try the prototype

To explore the design, open the [interactive prototype](design/workspace.html) locally in a browser. It uses demonstration data. Try enabling Google under Services and inspecting the plan to see two networks combined into one route. You can also try creating a service from domains, inspecting sample DNS requests, testing a backup resolver and restoring ISP DNS. The prototype includes full configuration import and export, grouping shared routes by service, and previews of commands and actions that still need firmware validation. The roadmap and acceptance criteria are in the [architecture and implementation plan (Russian)](ARCHITECTURE.md).

## License

Keenetic Manager is distributed under the [Apache License 2.0](LICENSE).

## Version history and documentation

The [changelog (Russian)](CHANGELOG.md) tracks work in progress and published versions. Each release has a version tag such as `v1.2.3` and a GitHub Release with installers.

When features, supported platforms, installation or first-run behavior change, update both README translations in the same pull request. Record user-visible changes in the changelog under **В разработке** (Unreleased). At release time, move them under the dated version number, publish the notes in GitHub Releases and check the installer links in the README.
