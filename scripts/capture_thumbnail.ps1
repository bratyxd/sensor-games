<#
.SYNOPSIS
    Captures a real, distinctive 16:9 in-game gameplay screenshot thumbnail for a Sensor Wall
    game (or the canonical sensor-game-template) by running its deterministic playtest script
    inside SensorHub offscreen (--hidden --capture-thumbnail) with Hub chrome hidden.
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/capture_thumbnail.ps1 -Game target-pop
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/capture_thumbnail.ps1 -Game template
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/capture_thumbnail.ps1 -Game target-pop -Width 640 -Height 360 -OutPath games/target-pop/thumbnail.png
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[a-z0-9][a-z0-9_-]*$')]
    [string]$Game,

    [string]$Playtest = '',

    [string]$OutPath = '',

    [ValidateRange(64, 3840)]
    [int]$Width = 640,

    [ValidateRange(36, 2160)]
    [int]$Height = 360,

    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Join-PathSegments {
    param(
        [Parameter(Mandatory = $true)][string]$Base,
        [Parameter(Mandatory = $true)][string[]]$Parts
    )
    $result = $Base
    foreach ($part in $Parts) {
        if (-not [string]::IsNullOrEmpty($part)) {
            $result = Join-Path $result $part
        }
    }
    return $result
}

function Ensure-BringSdk {
    param([Parameter(Mandatory = $true)][string]$RepoRoot)

    $propsPath = Join-Path $RepoRoot '.bring-sdk.props'
    $needsFetch = $true
    if (Test-Path -LiteralPath $propsPath) {
        try {
            [xml]$xml = Get-Content -LiteralPath $propsPath -Raw
            $node = $xml.SelectSingleNode('//BringSdkDir')
            if ($null -ne $node -and -not [string]::IsNullOrWhiteSpace($node.InnerText)) {
                $sdkDir = $node.InnerText.Trim()
                if (Test-Path -LiteralPath (Join-PathSegments $sdkDir @('src', 'BringEngine', 'BringEngine.csproj'))) {
                    $needsFetch = $false
                }
            }
        }
        catch {
            $needsFetch = $true
        }
    }

    if ($needsFetch) {
        $getSdk = Join-PathSegments $RepoRoot @('scripts', 'get_sdk.ps1')
        if (-not (Test-Path -LiteralPath $getSdk)) {
            throw "Bring SDK not configured and '$getSdk' not found."
        }
        Write-Host '[capture_thumbnail] Fetching Bring Engine SDK via scripts/get_sdk.ps1...'
        & $getSdk | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "scripts/get_sdk.ps1 failed with exit code $LASTEXITCODE."
        }
    }
}

function Resolve-RepoRelativePath {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string]$InputPath
    )
    if ([System.IO.Path]::IsPathRooted($InputPath)) {
        return [System.IO.Path]::GetFullPath($InputPath)
    }
    return [System.IO.Path]::GetFullPath((Join-Path $RepoRoot ($InputPath.Replace('/', [System.IO.Path]::DirectorySeparatorChar))))
}

function Find-GameProject {
    param([Parameter(Mandatory = $true)][string]$GameDir)

    $candidates = New-Object System.Collections.Generic.List[System.IO.FileInfo]
    foreach ($p in @(Get-ChildItem -LiteralPath $GameDir -Filter '*.csproj' -File -ErrorAction SilentlyContinue)) {
        if ($null -ne $p) { $candidates.Add($p) }
    }
    $srcDir = Join-Path $GameDir 'src'
    if (Test-Path -LiteralPath $srcDir) {
        foreach ($p in @(Get-ChildItem -LiteralPath $srcDir -Filter '*.csproj' -File -ErrorAction SilentlyContinue)) {
            if ($null -ne $p) { $candidates.Add($p) }
        }
    }
    if ($candidates.Count -eq 0) {
        throw "No plugin .csproj found in '$GameDir' or '$srcDir'."
    }
    if ($candidates.Count -gt 1) {
        $names = ($candidates | ForEach-Object { $_.FullName }) -join ', '
        throw "Multiple plugin .csproj files found in '$GameDir': $names"
    }
    return $candidates[0].FullName
}

function Assert-ValidPng {
    param(
        [Parameter(Mandatory = $true)][string]$PngPath,
        [Parameter(Mandatory = $true)][int]$ExpectedWidth,
        [Parameter(Mandatory = $true)][int]$ExpectedHeight
    )

    if (-not (Test-Path -LiteralPath $PngPath -PathType Leaf)) {
        throw "Expected thumbnail PNG was not created: '$PngPath'."
    }

    $info = Get-Item -LiteralPath $PngPath
    if ($info.Length -lt 32) {
        throw "Captured thumbnail PNG is empty or truncated ($($info.Length) bytes): '$PngPath'."
    }

    $header = New-Object byte[] 24
    $fs = [System.IO.File]::OpenRead($PngPath)
    try {
        $read = $fs.Read($header, 0, 24)
        if ($read -lt 24) {
            throw "Failed to read PNG header from '$PngPath'."
        }
    }
    finally {
        $fs.Dispose()
    }

    $pngSig = [byte[]]@(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)
    for ($i = 0; $i -lt 8; $i++) {
        if ($header[$i] -ne $pngSig[$i]) {
            throw "Captured file is not a valid PNG image: '$PngPath'."
        }
    }

    # Big-endian IHDR width & height at offsets 16..23
    $actualWidth = ([int]$header[16] -shl 24) -bor ([int]$header[17] -shl 16) -bor ([int]$header[18] -shl 8) -bor [int]$header[19]
    $actualHeight = ([int]$header[20] -shl 24) -bor ([int]$header[21] -shl 16) -bor ([int]$header[22] -shl 8) -bor [int]$header[23]

    if ($actualWidth -ne $ExpectedWidth -or $actualHeight -ne $ExpectedHeight) {
        throw "Captured PNG dimensions (${actualWidth}x${actualHeight}) do not match expected ${ExpectedWidth}x${ExpectedHeight}: '$PngPath'."
    }

    return [PSCustomObject]@{
        Path      = $PngPath
        SizeBytes = $info.Length
        Width     = $actualWidth
        Height    = $actualHeight
    }
}

# --- Main ---

$repoRoot = Split-Path -Parent $PSScriptRoot

if ($Game -ceq 'template' -or $Game -ceq 'sensor-game-template') {
    $gameDir = Join-PathSegments $repoRoot @('template', 'sensor-game-template')
    $displaySlug = 'sensor-game-template'
}
else {
    $gameDir = Join-PathSegments $repoRoot @('games', $Game)
    $displaySlug = $Game
}

if (-not (Test-Path -LiteralPath $gameDir -PathType Container)) {
    throw "Game directory not found: '$gameDir'."
}

$gameJsonPath = Join-Path $gameDir 'game.json'
if (-not (Test-Path -LiteralPath $gameJsonPath -PathType Leaf)) {
    throw "Game manifest not found: '$gameJsonPath'."
}

$resolvedOutPath = if ([string]::IsNullOrWhiteSpace($OutPath)) {
    Join-Path $gameDir 'thumbnail.png'
}
else {
    Resolve-RepoRelativePath -RepoRoot $repoRoot -InputPath $OutPath
}

$outParent = Split-Path -Parent $resolvedOutPath
if (-not [string]::IsNullOrEmpty($outParent) -and -not (Test-Path -LiteralPath $outParent)) {
    New-Item -ItemType Directory -Force -Path $outParent | Out-Null
}

$resolvedPlaytestPath = ''
if (-not [string]::IsNullOrWhiteSpace($Playtest)) {
    $resolvedPlaytestPath = Resolve-RepoRelativePath -RepoRoot $repoRoot -InputPath $Playtest
    if (-not (Test-Path -LiteralPath $resolvedPlaytestPath -PathType Leaf)) {
        throw "Playtest script not found: '$resolvedPlaytestPath'."
    }
}
else {
    $defaultPlaytest = Join-PathSegments $gameDir @('playtest', 'round.json')
    if (-not (Test-Path -LiteralPath $defaultPlaytest -PathType Leaf)) {
        throw "Default playtest script not found: '$defaultPlaytest'. Create playtest/round.json or pass -Playtest <path>."
    }
}

Write-Host "[capture_thumbnail] Capturing ${Width}x${Height} gameplay thumbnail for '$displaySlug'..."

# 1. Ensure Bring Engine SDK is present
Ensure-BringSdk -RepoRoot $repoRoot

# 2. Build target game plugin and SensorHub host
$gameCsproj = Find-GameProject -GameDir $gameDir
$hubCsproj = Join-PathSegments $repoRoot @('hub', 'SensorHub', 'SensorHub.csproj')
if (-not (Test-Path -LiteralPath $hubCsproj -PathType Leaf)) {
    throw "SensorHub project not found: '$hubCsproj'."
}

$hubDir = Split-Path -Parent $hubCsproj
$preferredHubExe = Join-PathSegments $hubDir @('bin', $Configuration, 'net10.0', 'SensorHub.exe')

if (-not $NoBuild) {
    Write-Host "[capture_thumbnail] Building game plugin '$gameCsproj' ($Configuration)..."
    & dotnet build $gameCsproj -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed for '$gameCsproj' (exit code $LASTEXITCODE)."
    }

    Write-Host "[capture_thumbnail] Building SensorHub '$hubCsproj' ($Configuration)..."
    & dotnet build $hubCsproj -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed for '$hubCsproj' (exit code $LASTEXITCODE)."
    }
}

$hubExePath = $null
if (Test-Path -LiteralPath $preferredHubExe -PathType Leaf) {
    $hubExePath = $preferredHubExe
}
else {
    $hubBinCfg = Join-PathSegments $hubDir @('bin', $Configuration)
    if (Test-Path -LiteralPath $hubBinCfg) {
        $found = Get-ChildItem -LiteralPath $hubBinCfg -Recurse -Filter 'SensorHub.exe' -File | Select-Object -First 1
        if ($null -ne $found) {
            $hubExePath = $found.FullName
        }
    }
}

if (-not $hubExePath -or -not (Test-Path -LiteralPath $hubExePath -PathType Leaf)) {
    throw "Compiled SensorHub.exe not found under '$hubDir\bin\$Configuration'. Run without -NoBuild."
}

# 3. Run SensorHub offscreen capture in an isolated temp --data-dir
$tempDataDir = Join-Path ([System.IO.Path]::GetTempPath()) "sensor-thumb-$displaySlug-$PID"
if (Test-Path -LiteralPath $tempDataDir) {
    Remove-Item -LiteralPath $tempDataDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $tempDataDir | Out-Null

try {
    $hubArgs = New-Object System.Collections.Generic.List[string]
    $hubArgs.Add('--hidden')
    $hubArgs.Add('--data-dir')
    $hubArgs.Add($tempDataDir)
    $hubArgs.Add('--playtest-game')
    $hubArgs.Add($gameDir)
    $hubArgs.Add('--capture-thumbnail')
    $hubArgs.Add($resolvedOutPath)
    $hubArgs.Add('--thumb-width')
    $hubArgs.Add([string]$Width)
    $hubArgs.Add('--thumb-height')
    $hubArgs.Add([string]$Height)

    if (-not [string]::IsNullOrWhiteSpace($resolvedPlaytestPath)) {
        $hubArgs.Add('--playtest')
        $hubArgs.Add($resolvedPlaytestPath)
    }

    Write-Host "[capture_thumbnail] Running SensorHub offscreen capture..."
    & $hubExePath @($hubArgs.ToArray())
    if ($LASTEXITCODE -ne 0) {
        throw "SensorHub thumbnail capture failed for '$displaySlug' (exit code $LASTEXITCODE)."
    }
}
finally {
    if (Test-Path -LiteralPath $tempDataDir) {
        Remove-Item -LiteralPath $tempDataDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# 4. Validate output PNG exists, is non-empty, and matches target dimensions
$validated = Assert-ValidPng -PngPath $resolvedOutPath -ExpectedWidth $Width -ExpectedHeight $Height

Write-Host "[capture_thumbnail] Done!"
Write-Host "  Game       : $displaySlug"
Write-Host "  Thumbnail  : $($validated.Path)"
Write-Host "  Dimensions : $($validated.Width)x$($validated.Height) PNG ($($validated.SizeBytes) bytes)"
