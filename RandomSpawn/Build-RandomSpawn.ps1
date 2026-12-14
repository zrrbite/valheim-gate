<#
.SYNOPSIS
    Builds RandomSpawn and packages it as a Thunderstore-style zip that r2modman can import.

.DESCRIPTION
    Output: RandomSpawn\dist\RandomSpawn-<version>.zip, holding manifest.json, icon.png,
    README.md and plugins\RandomSpawn.dll. That zip is what goes to the other players:
    r2modman > Settings > Import local mod, or unzip plugins\RandomSpawn.dll into
    Valheim\BepInEx\plugins\ by hand.

    The version lives in two places, RandomSpawn.csproj <Version> and Plugin.PluginVersion;
    this refuses to package when they disagree.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$csproj = Join-Path $here 'RandomSpawn.csproj'

$version = ([xml](Get-Content $csproj -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$pluginSource = Get-Content (Join-Path $here 'src\Plugin.cs') -Raw
if ($pluginSource -notmatch 'PluginVersion\s*=\s*"([^"]+)"') { throw 'PluginVersion not found in src\Plugin.cs' }
if ($Matches[1] -ne $version) {
    throw "Version mismatch: RandomSpawn.csproj says $version, Plugin.PluginVersion says $($Matches[1]). Make them agree."
}

Write-Host "Building RandomSpawn $version..."
& dotnet build $csproj -c Release -nologo -v:minimal
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

$dll = Join-Path $here 'bin\Release\RandomSpawn.dll'
$stage = Join-Path $here 'dist\stage'
$zip = Join-Path $here "dist\RandomSpawn-$version.zip"

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force (Join-Path $stage 'plugins') | Out-Null

Copy-Item $dll (Join-Path $stage 'plugins\RandomSpawn.dll')
Copy-Item (Join-Path $here 'thunderstore\icon.png') $stage
Copy-Item (Join-Path $here 'README.md') $stage

$manifest = [ordered]@{
    name           = 'RandomSpawn'
    version_number = $version
    website_url    = ''
    description    = 'Each character starts its first visit to a world somewhere random instead of at the Sacrificial Stones.'
    dependencies   = @('denikson-BepInExPack_Valheim-5.4.2360')
}
# Thunderstore wants UTF-8 without a byte-order mark.
[IO.File]::WriteAllText((Join-Path $stage 'manifest.json'), ($manifest | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))

if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
Remove-Item $stage -Recurse -Force

Write-Host "Packaged: $zip"
