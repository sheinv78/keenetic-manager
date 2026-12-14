#requires -Version 7.2
param([string]$PreviousInstaller)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Для проверки установщика нужна Windows x64.' }
$root = Split-Path $PSScriptRoot -Parent
$version = ([xml](Get-Content -LiteralPath "$root/src/KeeneticManager.Desktop/KeeneticManager.Desktop.csproj" -Raw)).Project.PropertyGroup.Version
$name = "KeeneticManager-$version-win-x64"
$setup = "$root\bin\releases\$name-setup.exe"
$archive = "$root\bin\releases\$name.zip"
$key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\KeeneticManager.Desktop_is1'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Keenetic Manager.lnk'
$desktop = Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'Keenetic Manager.lnk'
$work = Join-Path $root ("bin\checks\setup-" + [Guid]::NewGuid().ToString('N'))
$folder = Join-Path $work 'Test installation'
$entry = Join-Path $folder 'KeeneticManager.Desktop.exe'
$quiet = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-'
if ((Test-Path $key) -or (Test-Path -LiteralPath $shortcut) -or (Test-Path -LiteralPath $desktop) -or
    (Get-Process -Name KeeneticManager.Desktop -ErrorAction SilentlyContinue)) {
    throw 'Для проверки нужен сеанс без установленного приложения, его ярлыков и запущенных копий.'
}
foreach ($file in $setup, $archive) {
    if ((Get-FileHash -LiteralPath $file).Hash -ne (Get-Content -LiteralPath "$file.sha256" -First 1).Split(' ')[0]) {
        throw "Не совпала контрольная сумма $file"
    }
}
function Invoke-SetupCheck($file, $arguments) {
    $process = Start-Process -FilePath $file -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode) { throw "Ошибка $($process.ExitCode) при запуске $file" }
}
function Get-ProfileSnapshot {
    $data = Join-Path $env:LOCALAPPDATA 'KeeneticManager'
    if (Test-Path -LiteralPath $data) {
        Get-ChildItem -LiteralPath $data -File -Recurse -Force | Sort-Object FullName |
            ForEach-Object { $_.FullName + (Get-FileHash -LiteralPath $_.FullName).Hash }
    }
}
function Confirm-Installation {
    if ((Get-ItemPropertyValue $key InstallLocation).TrimEnd('\') -ne $folder) { throw 'Неверная папка установки.' }
    if ((New-Object -ComObject WScript.Shell).CreateShortcut($shortcut).TargetPath -ne $entry) {
        throw 'Ярлык не указывает на установленное приложение.'
    }
    if (Get-Process -Name KeeneticManager.Desktop -ErrorAction SilentlyContinue) { throw 'Приложение запустилось автоматически.' }
    Invoke-SetupCheck $entry '--check-startup'
}
[void][IO.Directory]::CreateDirectory($work)
$before = @(Get-ProfileSnapshot)
try {
    $first = $PreviousInstaller ? (Resolve-Path -LiteralPath $PreviousInstaller).Path : $setup
    Invoke-SetupCheck $first "$quiet /LANG=russian /DIR=""$folder"" /LOG=""$work\install.log"""
    Confirm-Installation
    if (Test-Path -LiteralPath $desktop) { throw 'Ярлык на рабочем столе создан без выбора.' }
    Invoke-SetupCheck $setup "$quiet /LANG=english /TASKS=desktopicon /LOG=""$work\update.log"""
    Confirm-Installation
    if (!(Test-Path -LiteralPath $desktop) -or (Get-ItemPropertyValue $key DisplayVersion) -ne $version) {
        throw 'После обновления не совпала версия или не создан ярлык.'
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        foreach ($item in $zip.Entries) {
            if (!$item.Name -or $item.FullName -eq "$name/START.txt") { continue }
            $path = Join-Path $folder $item.FullName.Substring($name.Length + 1)
            $stream = $item.Open()
            try {
                if ((Get-FileHash -InputStream $stream).Hash -ne (Get-FileHash -LiteralPath $path).Hash) {
                    throw "После установки не совпал файл $path"
                }
            } finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
    if (Compare-Object $before @(Get-ProfileSnapshot)) { throw 'При обновлении изменились данные приложения.' }
}
finally {
    $uninstaller = Join-Path $folder 'unins000.exe'
    if ((Test-Path -LiteralPath $uninstaller) -and (Test-Path $key) -and
        (Get-ItemPropertyValue $key InstallLocation).TrimEnd('\') -eq $folder) {
        Invoke-SetupCheck $uninstaller "$quiet /LOG=""$work\uninstall.log"""
    }
}
if ((Test-Path $key) -or (Test-Path -LiteralPath $shortcut) -or (Test-Path -LiteralPath $desktop) -or
    (Test-Path -LiteralPath $folder)) { throw 'После удаления остались файлы, ярлыки или запись в реестре.' }
if (Compare-Object $before @(Get-ProfileSnapshot)) { throw 'При удалении изменились данные приложения.' }
Write-Output "Установка, запуск, обновление и удаление проверены. Журналы в $work"
