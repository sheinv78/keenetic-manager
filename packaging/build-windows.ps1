#requires -Version 7.2
param([switch]$Installer, [string]$Compiler)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Для проверки пакета нужна Windows x64.' }
if ($Installer) {
    if (!$Compiler) {
        $Compiler = @(
            (Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue).Source
            "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
            "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
        ) | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
    }
    if (!$Compiler -or !(Test-Path -LiteralPath $Compiler -PathType Leaf)) {
        throw 'Установите Inno Setup версии 6.5.2 или новее либо укажите путь к ISCC.exe через -Compiler.'
    }
}
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'src/KeeneticManager.Desktop/KeeneticManager.Desktop.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
$name = "KeeneticManager-$version-win-x64"
$output = Join-Path $root 'bin/releases'
$work = Join-Path $root ("bin/package-" + [Guid]::NewGuid().ToString('N'))
$publish = Join-Path $work $name
$archive = Join-Path $work "$name.zip"
$unpacked = Join-Path $work 'verified'
$entry = 'KeeneticManager.Desktop.exe'

# Отдельный каталог на каждую сборку исключает остатки прежних версий и пользовательские настройки.
dotnet publish $project -c Release -r win-x64 --self-contained true --nologo -o $publish -p:DebugSymbols=false -p:DebugType=None -p:TreatWarningsAsErrors=true
if ($LASTEXITCODE) { throw 'Не удалось собрать приложение.' }
foreach ($file in 'README.ru.md','README.md','CHANGELOG.md','LICENSE') {
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $publish
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'START.txt') -Destination $publish
foreach ($file in 'ARCHITECTURE.md','ROADMAP.md','ROADMAP.ru.md','assets/keenetic-manager.jpg',
    'assets/routes-en.png','assets/routes-ru.png','assets/services-en.png','assets/services-ru.png','assets/plan-en.png','assets/plan-ru.png',
    'assets/vpn-cards-en.png','assets/vpn-cards-ru.png','assets/vpn-transfer-en.png','assets/vpn-transfer-ru.png',
    'assets/vpn-plan-en.png','assets/vpn-plan-ru.png','assets/dns-en.png','assets/dns-ru.png',
    'assets/vpn-recovery-en.png','assets/vpn-recovery-ru.png',
    'assets/dns-workspace-en.png','assets/dns-workspace-ru.png',
    'assets/editor-dark-en.png','assets/editor-dark-ru.png','assets/comments-en.png','assets/comments-ru.png',
    'src/KeeneticManager.Desktop/Assets/keenetic-manager.png','design/workspace.html') {
    $destination = Join-Path $publish $file
    [void][IO.Directory]::CreateDirectory((Split-Path $destination))
    Copy-Item -LiteralPath (Join-Path $root $file) -Destination $destination
}

$runtime = Get-Content -LiteralPath (Join-Path $publish 'KeeneticManager.Desktop.runtimeconfig.json') -Raw | ConvertFrom-Json
$framework = $runtime.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App'
if (!$framework) { throw 'В поставке отсутствует среда .NET.' }
$assets = Get-Content -LiteralPath (Join-Path (Split-Path $project) 'obj/project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
$deps = Get-Content -LiteralPath (Join-Path $publish 'KeeneticManager.Desktop.deps.json') -Raw | ConvertFrom-Json -AsHashtable
$notices = New-Item -ItemType Directory -Path (Join-Path $publish 'licenses')
$packages = @("microsoft.netcore.app.runtime.win-x64/$($framework.version)") + @($deps.libraries.Values.path | Where-Object { $_ })
foreach ($package in $packages) {
    foreach ($cache in $assets.packageFolders.Keys) {
        $location = Join-Path $cache $package
        if (!(Test-Path -LiteralPath $location)) { continue }
        $label = $package.Replace('/', '-')
        foreach ($file in Get-ChildItem -LiteralPath $location -File | Where-Object Name -Match '^(LICENSE|THIRD-PARTY-NOTICES)(\.(txt|md))?$') {
            Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $notices.FullName "$label-$($file.BaseName).txt")
        }
        break
    }
}
$packages | Set-Content -LiteralPath (Join-Path $notices.FullName 'packages.txt') -Encoding utf8
[IO.Compression.ZipFile]::CreateFromDirectory($publish, $archive, [IO.Compression.CompressionLevel]::Optimal, $true)
[IO.Compression.ZipFile]::ExtractToDirectory($archive, $unpacked)
$verified = Join-Path $unpacked $name
foreach ($file in Get-ChildItem -LiteralPath $publish -Recurse -File) {
    $relative = [IO.Path]::GetRelativePath($publish, $file.FullName)
    $copy = Join-Path $verified $relative
    if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) {
        throw "Содержимое архива не совпало с исходным файлом $relative"
    }
}
$process = Start-Process -FilePath (Join-Path $verified $entry) -WorkingDirectory $verified -ArgumentList '--check-startup' -PassThru -WindowStyle Hidden
if (!$process.WaitForExit(45000) -or $process.ExitCode -ne 0) { throw 'Проверка запуска из архива не пройдена.' }
[void][IO.Directory]::CreateDirectory($output)
if ($Installer) {
    # Inno Setup принимает BMP или PNG. Для мастера берём ту же обложку, что и для README.
    $cover = Join-Path $work 'wizard-cover.bmp'
    $image = [System.Drawing.Image]::FromFile((Join-Path $verified 'assets/keenetic-manager.jpg'))
    try { $image.Save($cover, [System.Drawing.Imaging.ImageFormat]::Bmp) }
    finally { $image.Dispose() }
    & $Compiler /Qp "/DAppVersion=$version" "/DPayload=$verified" "/DWizardCover=$cover" "/O$work" (Join-Path $PSScriptRoot 'windows.iss')
    if ($LASTEXITCODE) { throw 'Не удалось собрать установщик Windows.' }
    $setup = "$name-setup.exe"
    $destination = Join-Path $output $setup
    [IO.File]::Move((Join-Path $work $setup), $destination, $true)
    $checksum = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
    "$checksum  $setup" | Set-Content -LiteralPath "$destination.sha256" -Encoding ascii
    Write-Output $destination
    Write-Output $checksum
}
$target = Join-Path $output "$name.zip"
[IO.File]::Move($archive, $target, $true)
$hash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $name.zip" | Set-Content -LiteralPath "$target.sha256" -Encoding ascii
Write-Output "Проверена сборка $version (.NET $($framework.version))"
Write-Output $target
Write-Output $hash
$ready = Join-Path $output $name
if (!(Test-Path -LiteralPath $ready)) {
    [IO.Directory]::Move($verified, $ready)
    Write-Output (Join-Path $ready $entry)
}
else {
    Write-Output 'Папка прежней сборки сохранена. Распакуйте новый ZIP в отдельную папку.'
}
# Удаляем только рабочую папку этой сборки после проверки и сохранения архива.
$resolved = Get-Item -LiteralPath $work
if ($resolved.Parent.FullName -eq (Join-Path $root 'bin') -and $resolved.Name -match '^package-[a-f0-9]{32}$' -and !$resolved.LinkType) {
    Remove-Item -LiteralPath $resolved.FullName -Recurse -Force
}
