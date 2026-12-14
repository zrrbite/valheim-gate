<#
.SYNOPSIS
    Installs RandomSpawn into this machine's Valheim, with BepInEx if it is not there yet.

.DESCRIPTION
    Players who use r2modman do not need this: they import the zip from Build-RandomSpawn.ps1.
    This is the by-hand route, for this box and for anyone without a mod manager.

    BepInEx goes into the game folder itself (winhttp.dll, doorstop_config.ini, the BepInEx
    folder). It loads before the game and leaves assembly_valheim.dll alone, so it sits beside
    the saga mod's patched assembly without touching it.

      .\Install-RandomSpawn.ps1                     # BepInEx if missing, then the plugin
      .\Install-RandomSpawn.ps1 -Uninstall          # the plugin only
      .\Install-RandomSpawn.ps1 -Uninstall -RemoveBepInEx   # and BepInEx, back to vanilla loading

.PARAMETER GamePath
    The Valheim folder (the one holding valheim.exe). Found through Steam when left out.

.PARAMETER BepInExZip
    A downloaded BepInExPack_Valheim zip to use instead of fetching it from Thunderstore.
#>
[CmdletBinding()]
param(
    [string]$GamePath,
    [string]$BepInExZip,
    [switch]$Uninstall,
    [switch]$RemoveBepInEx
)

$ErrorActionPreference = 'Stop'
$PackVersion = '5.4.2360'
$PackUrl = "https://thunderstore.io/package/download/denikson/BepInExPack_Valheim/$PackVersion/"

function Find-Valheim {
    $steamPath = $null
    foreach ($k in @('HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam')) {
        if (Test-Path $k) {
            $p = Get-ItemProperty $k -ErrorAction SilentlyContinue
            if ($p.SteamPath) { $steamPath = $p.SteamPath } elseif ($p.InstallPath) { $steamPath = $p.InstallPath }
            if ($steamPath) { break }
        }
    }
    $libraries = New-Object System.Collections.Generic.List[string]
    if ($steamPath) {
        $steamPath = $steamPath -replace '/', '\'
        $libraries.Add($steamPath)
        $vdf = Join-Path $steamPath 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) {
                $libraries.Add(($m.Groups[1].Value -replace '\\\\', '\'))
            }
        }
    }
    $libraries.Add('C:\Program Files (x86)\Steam')
    foreach ($lib in $libraries) {
        $candidate = Join-Path $lib 'steamapps\common\Valheim'
        if (Test-Path (Join-Path $candidate 'valheim.exe')) { return $candidate }
    }
    return $null
}

if (-not $GamePath) { $GamePath = Find-Valheim }
if (-not $GamePath -or -not (Test-Path (Join-Path $GamePath 'valheim.exe'))) {
    throw 'Valheim not found. Pass -GamePath "X:\...\steamapps\common\Valheim".'
}
if (Get-Process valheim -ErrorAction SilentlyContinue) {
    throw 'Valheim is running. Quit it first: its files are locked while it runs.'
}
Write-Host "Valheim: $GamePath"

$pluginDir = Join-Path $GamePath 'BepInEx\plugins\RandomSpawn'

if ($Uninstall) {
    if (Test-Path $pluginDir) { Remove-Item $pluginDir -Recurse -Force; Write-Host 'Removed the RandomSpawn plugin.' }
    else { Write-Host 'RandomSpawn was not installed.' }
    if ($RemoveBepInEx) {
        $others = @(Get-ChildItem (Join-Path $GamePath 'BepInEx\plugins') -ErrorAction SilentlyContinue)
        if ($others.Count -gt 0) {
            throw "Other plugins are still in BepInEx\plugins ($($others.Name -join ', ')). Not removing BepInEx under them."
        }
        foreach ($item in @('winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'changelog.txt',
                            'start_game_bepinex.sh', 'start_server_bepinex.sh', 'doorstop_libs', 'BepInEx')) {
            $path = Join-Path $GamePath $item
            if (Test-Path $path) { Remove-Item $path -Recurse -Force; Write-Host "Removed $item" }
        }
        Write-Host 'BepInEx removed: the game loads as it did before.'
    }
    return
}

# BepInEx first, if this game has none.
$preloader = Join-Path $GamePath 'BepInEx\core\BepInEx.Preloader.dll'
if (-not (Test-Path $preloader) -or -not (Test-Path (Join-Path $GamePath 'winhttp.dll'))) {
    $work = Join-Path ([IO.Path]::GetTempPath()) ("RandomSpawn-bepinex-" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force $work | Out-Null
    try {
        if (-not $BepInExZip) {
            $BepInExZip = Join-Path $work 'pack.zip'
            Write-Host "Downloading BepInExPack_Valheim $PackVersion from Thunderstore..."
            Invoke-WebRequest -Uri $PackUrl -OutFile $BepInExZip -UseBasicParsing
        }
        $extract = Join-Path $work 'x'
        Expand-Archive -Path $BepInExZip -DestinationPath $extract -Force
        $packRoot = Join-Path $extract 'BepInExPack_Valheim'
        if (-not (Test-Path (Join-Path $packRoot 'winhttp.dll'))) { throw "Not a BepInExPack_Valheim zip: $BepInExZip" }
        Copy-Item (Join-Path $packRoot '*') $GamePath -Recurse -Force
        Write-Host "Installed BepInExPack_Valheim $PackVersion."
    }
    finally {
        Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}
else {
    Write-Host 'BepInEx is already installed.'
}

$dll = Join-Path $PSScriptRoot 'bin\Release\RandomSpawn.dll'
if (-not (Test-Path $dll)) { throw "No build at $dll. Run .\Build-RandomSpawn.ps1 first." }
New-Item -ItemType Directory -Force $pluginDir | Out-Null
Copy-Item $dll $pluginDir -Force
Write-Host "Installed RandomSpawn into $pluginDir"
Write-Host ''
Write-Host 'Start Valheim through Steam as usual. BepInEx opens a console window beside the game;'
Write-Host 'the plugin logs to BepInEx\LogOutput.log (look for [Info   :RandomSpawn]).'
