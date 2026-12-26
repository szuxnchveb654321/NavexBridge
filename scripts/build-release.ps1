<#
.SYNOPSIS
Builds NavexBridge, both identity presences, and the unified GitHub release zip.

.EXAMPLE
dotnet build is available on PATH:
    powershell -ExecutionPolicy Bypass -File .\scripts\build-release.ps1

.EXAMPLE
Use a private SDK:
    powershell -ExecutionPolicy Bypass -File .\scripts\build-release.ps1 -Dotnet D:\path\to\dotnet.exe
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Dotnet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path -Parent $PSScriptRoot
$MainProject = Join-Path $RepoRoot 'src\NavexBridge\NavexBridge.csproj'
$PresenceRoot = Join-Path $RepoRoot 'src\Presence'
$Dist = Join-Path $RepoRoot 'dist'

function Invoke-ProjectBuild([string]$Project) {
    Write-Host "==> Building $Project"
    & $Dotnet build $Project -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed for $Project (exit code $LASTEXITCODE)."
    }
}

if (-not (Test-Path -LiteralPath $MainProject)) {
    throw "Main project not found: $MainProject"
}
[xml]$ProjectXml = Get-Content -Raw -LiteralPath $MainProject
$RawVersion = [string]$ProjectXml.Project.PropertyGroup.Version
if (-not $RawVersion) { throw 'Could not read Version from NavexBridge.csproj.' }
$Version = $RawVersion -replace '\.0$', ''

Invoke-ProjectBuild $MainProject
Invoke-ProjectBuild (Join-Path $PresenceRoot 'vnavmesh\vnavmesh.csproj')
Invoke-ProjectBuild (Join-Path $PresenceRoot 'MappingTheRealm\MappingTheRealm.csproj')

$MainBin = Join-Path $RepoRoot "src\NavexBridge\bin\$Configuration"
$PresenceVnavBin = Join-Path $PresenceRoot "vnavmesh\bin\$Configuration"
$PresenceMtrBin = Join-Path $PresenceRoot "MappingTheRealm\bin\$Configuration"
$GeneratedManifest = Join-Path $MainBin 'NavexBridge\NavexBridge.json'

$Required = @(
    (Join-Path $MainBin 'NavexBridge.dll'),
    (Join-Path $MainBin 'NavexBridge.deps.json'),
    $GeneratedManifest,
    (Join-Path $PresenceVnavBin 'vnavmesh.dll'),
    (Join-Path $PresenceVnavBin 'vnavmesh.deps.json'),
    (Join-Path $PresenceVnavBin 'vnavmesh.json'),
    (Join-Path $PresenceMtrBin 'MappingTheRealm.dll'),
    (Join-Path $PresenceMtrBin 'MappingTheRealm.deps.json'),
    (Join-Path $PresenceMtrBin 'MappingTheRealm.json')
)
foreach ($Path in $Required) {
    if (-not (Test-Path -LiteralPath $Path)) { throw "Build output missing: $Path" }
}

$Stage = Join-Path $Dist ".staging-$Version"
$Zip = Join-Path $Dist "NavexBridge-$Version.zip"
if (Test-Path -LiteralPath $Stage) { Remove-Item -LiteralPath $Stage -Recurse -Force }
if (-not (Test-Path -LiteralPath $Dist)) { New-Item -ItemType Directory -Path $Dist | Out-Null }
if (Test-Path -LiteralPath $Zip) { Remove-Item -LiteralPath $Zip -Force }

try {
    # Main plugin files live at the zip root for Dalamud's plugin loader.
    New-Item -ItemType Directory -Path $Stage | Out-Null
    foreach ($Name in @('NavexBridge.dll', 'NavexBridge.deps.json')) {
        Copy-Item -LiteralPath (Join-Path $MainBin $Name) -Destination (Join-Path $Stage $Name)
    }
    Copy-Item -LiteralPath $GeneratedManifest -Destination (Join-Path $Stage 'NavexBridge.json')

    # Keep the runtime layout consumed by installer\install.ps1.
    foreach ($Pair in @(
            @($PresenceVnavBin, 'Presence\vnavmesh\bin\Release', 'vnavmesh'),
            @($PresenceMtrBin, 'Presence\MappingTheRealm\bin\Release', 'MappingTheRealm'))) {
        $Destination = Join-Path $Stage $Pair[1]
        New-Item -ItemType Directory -Path $Destination -Force | Out-Null
        foreach ($Suffix in @('.dll', '.deps.json', '.json')) {
            $Name = $Pair[2] + $Suffix
            Copy-Item -LiteralPath (Join-Path $Pair[0] $Name) -Destination (Join-Path $Destination $Name)
        }
    }

    foreach ($Name in @('install.cmd', 'install.ps1', 'uninstall.cmd')) {
        Copy-Item -LiteralPath (Join-Path $RepoRoot "installer\$Name") -Destination (Join-Path $Stage $Name)
    }
    foreach ($Name in @('README.md', 'CHANGELOG.md')) {
        Copy-Item -LiteralPath (Join-Path $RepoRoot $Name) -Destination (Join-Path $Stage $Name)
    }

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $Archive = [IO.Compression.ZipFile]::Open($Zip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $Files = Get-ChildItem -LiteralPath $Stage -Recurse -File | Sort-Object FullName
        foreach ($File in $Files) {
            $EntryName = $File.FullName.Substring($Stage.Length + 1).Replace('\', '/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $Archive, $File.FullName, $EntryName, [IO.Compression.CompressionLevel]::Optimal)
        }
    } finally {
        $Archive.Dispose()
    }

    $Hash = (Get-FileHash -LiteralPath $Zip -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host ''
    Write-Host "Release archive: $Zip"
    Write-Host "SHA-256: $Hash"
    Write-Host "Source manifest copy for local dev builds: $MainBin\NavexBridge.json"
} finally {
    if (Test-Path -LiteralPath $Stage) { Remove-Item -LiteralPath $Stage -Recurse -Force }
}
