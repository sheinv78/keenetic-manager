#!/usr/bin/env bash
set -euo pipefail
umask 022
cd "$(dirname "$0")/.."
test "$(dpkg --print-architecture)" = amd64
project=src/KeeneticManager.Desktop
version=$(dotnet msbuild "$project/KeeneticManager.Desktop.csproj" -getProperty:Version)
dpkg --validate-version "$version"
name="keenetic-manager_${version}_amd64.deb"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
stage="$work/stage"
app="$stage/opt/keenetic-manager"
docs="$stage/usr/share/doc/keenetic-manager"
desktop="$stage/usr/share/applications/keenetic-manager.desktop"

dotnet publish "$project" -c Release -r linux-x64 --self-contained true --nologo \
    --artifacts-path "$work/artifacts" -o "$app" -p:DebugSymbols=false -p:DebugType=None -p:TreatWarningsAsErrors=true
install -d "$stage/DEBIAN" "$stage/usr/bin" "$(dirname "$desktop")" "$docs/licenses"
ln -s ../../opt/keenetic-manager/KeeneticManager.Desktop "$stage/usr/bin/keenetic-manager"
install -Dm644 "$project/Assets/keenetic-manager.png" "$stage/usr/share/icons/hicolor/512x512/apps/keenetic-manager.png"
install -m644 LICENSE "$docs/copyright"
ln -s copyright "$docs/LICENSE"
install -m644 README.md README.ru.md CHANGELOG.md ARCHITECTURE.md ROADMAP.md ROADMAP.ru.md "$docs"
install -d "$docs/assets" "$docs/design"
install -m644 assets/keenetic-manager.jpg assets/{routes,services,plan,vpn-cards,vpn-transfer,vpn-plan,vpn-recovery,dns,dns-workspace,editor-dark,comments}-{en,ru}.png "$docs/assets"
install -m644 design/workspace.html "$docs/design"
cat > "$desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Keenetic Manager
Comment=Manage Keenetic and Netcraze routes
Comment[ru]=Управление маршрутами Keenetic и Netcraze
Exec=keenetic-manager
Icon=keenetic-manager
Categories=Network;
Terminal=false
EOF
desktop-file-validate "$desktop"

# Берём лицензии из тех же пакетов, которые вошли в поставку.
python3 - "$work/artifacts/obj/KeeneticManager.Desktop/project.assets.json" "$app" "$docs/licenses" <<'PY'
import json
import shutil
import sys
from pathlib import Path

assets, app, notices = map(Path, sys.argv[1:])
folders = json.loads(assets.read_text())["packageFolders"]
runtime = json.loads((app / "KeeneticManager.Desktop.runtimeconfig.json").read_text())
framework = next(item for item in runtime["runtimeOptions"]["includedFrameworks"]
                 if item["name"] == "Microsoft.NETCore.App")
deps = json.loads((app / "KeeneticManager.Desktop.deps.json").read_text())
packages = {item["path"] for item in deps["libraries"].values() if "path" in item}
packages.add("microsoft.netcore.app.runtime.linux-x64/" + framework["version"])
(notices / "packages.txt").write_text("\n".join(sorted(packages)) + "\n")
for package in packages:
    location = next(Path(root) / package for root in folders if (Path(root) / package).is_dir())
    for file in location.iterdir():
        if file.is_file() and file.stem.upper() in {"LICENSE", "THIRD-PARTY-NOTICES"}:
            shutil.copyfile(file, notices / (package.replace("/", "-") + "-" + file.name))
PY

cat > "$stage/DEBIAN/control" <<EOF
Package: keenetic-manager
Version: $version
Architecture: amd64
Maintainer: Keenetic Manager <sheinv78@users.noreply.github.com>
Section: net
Priority: optional
Installed-Size: $(du -sk "$stage/opt" "$stage/usr" | awk '{sum += $1} END {print sum}')
Depends: libc6, libgcc-s1, libstdc++6, libssl3t64 | libssl3, libicu74 | libicu72 | libicu76, libgssapi-krb5-2, zlib1g, libfontconfig1, libx11-6, libxext6, libxrandr2, libxi6, libxcursor1, libice6, libsm6, libxrender1, libgl1
Recommends: libsecret-tools, gnome-keyring
Description: Desktop route manager for Keenetic and Netcraze routers
EOF
find "$app" -type f -exec chmod 644 {} +
chmod 755 "$app/KeeneticManager.Desktop"
dpkg-deb --root-owner-group -Zxz -z3 --build "$stage" "$work/$name"
dpkg-deb -x "$work/$name" "$work/check"
for path in opt usr; do
    diff -qr --no-dereference "$stage/$path" "$work/check/$path"
done
timeout 45s "$work/check/usr/bin/keenetic-manager" --check-startup
(cd "$work" && sha256sum "$name" > "$name.sha256")
mkdir -p bin/releases
mv "$work/$name" "$work/$name.sha256" bin/releases/
