<#
.SYNOPSIS
    Downloads/verifies Bring Engine SDK v0.26.0 from bratyxd/bring-engine GitHub Releases
    into $env:USERPROFILE\.bring\sdk\v0.26.0 and writes repo-root .bring-sdk.props.
.USAGE
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/get_sdk.ps1
#>
param(
    [string]$Version = 'v0.26.0'
)

$ErrorActionPreference = 'Stop'
$repo = 'bratyxd/bring-engine'

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if (-not $dotnet) {
    throw "get_sdk: 'dotnet' SDK not found on PATH (.NET 10+ SDK is required)."
}

$rawVerLines = @(& dotnet --version)
if ($LASTEXITCODE -ne 0 -or $rawVerLines.Count -eq 0) {
    throw "get_sdk: failed to query 'dotnet --version' (exit code $LASTEXITCODE)."
}

$verText = $null
foreach ($line in $rawVerLines) {
    if ($null -eq $line) { continue }
    $trimmed = ([string]$line).Trim()
    if ($trimmed -match '^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$') {
        $verText = $trimmed
    }
}
if (-not $verText) {
    $joined = ($rawVerLines | Where-Object { $null -ne $_ } | ForEach-Object { ([string]$_).Trim() }) -join ' | '
    throw "get_sdk: failed to parse semantic version from 'dotnet --version' output: '$joined'."
}

$major = [int](($verText -split '\.')[0])
if ($major -lt 10) {
    throw "get_sdk: .NET 10+ SDK required, found $verText."
}

$userHome = if ($env:USERPROFILE) { $env:USERPROFILE } else { $HOME }
$dir = Join-Path $userHome ".bring\sdk\$Version"

if (-not (Test-Path -LiteralPath (Join-Path $dir 'src\BringEngine\BringEngine.csproj'))) {
    $gh = Get-Command gh -ErrorAction SilentlyContinue
    if (-not $gh) {
        throw "get_sdk: 'gh' CLI not found on PATH and Bring Engine SDK $Version is not cached at $dir."
    }

    $parentDir = Split-Path -Parent $dir
    New-Item -ItemType Directory -Force -Path $parentDir | Out-Null

    # Stage download and extraction in a sibling directory under $parentDir (same drive/volume as $dir)
    # so Move-Item never fails across different Windows volumes.
    $tmp = Join-Path $parentDir ".tmp-bring-sdk-$Version-$PID"
    if (Test-Path -LiteralPath $tmp) {
        Remove-Item -LiteralPath $tmp -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $tmp | Out-Null
    try {
        Write-Host "Downloading Bring Engine SDK $Version from $repo..."
        & gh release download $Version -R $repo -p 'bring-sdk-*.zip' -D $tmp --clobber
        if ($LASTEXITCODE -ne 0) {
            throw "get_sdk: failed to download bring-sdk-*.zip for release $Version from $repo."
        }

        $zipFile = Get-ChildItem -LiteralPath $tmp -Filter '*.zip' -File | Select-Object -First 1
        if ($null -eq $zipFile) {
            throw "get_sdk: downloaded archive not found in $tmp."
        }

        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $extractDir = Join-Path $tmp 'extract'
        [System.IO.Compression.ZipFile]::ExtractToDirectory($zipFile.FullName, $extractDir)

        # The zip holds one top-level folder (bring-sdk-<tag>): that folder is the SDK root.
        $innerEntry = Get-ChildItem -LiteralPath $extractDir -Directory | Select-Object -First 1
        $inner = if ($null -ne $innerEntry) { $innerEntry.FullName } else { $extractDir }

        if (-not (Test-Path -LiteralPath (Join-Path $inner 'src\BringEngine\BringEngine.csproj'))) {
            throw "get_sdk: extracted Bring Engine SDK at $inner is incomplete (missing BringEngine.csproj)."
        }

        if (Test-Path -LiteralPath $dir) {
            Remove-Item -LiteralPath $dir -Recurse -Force
        }

        try {
            Move-Item -LiteralPath $inner -Destination $dir
        }
        catch [System.IO.IOException] {
            # Cross-volume/reparse-point fallback
            Copy-Item -LiteralPath $inner -Destination $dir -Recurse -Force
        }
    }
    finally {
        if (Test-Path -LiteralPath $tmp) {
            Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}

$csprojPath = Join-Path $dir 'src\BringEngine\BringEngine.csproj'
$agentsPath = Join-Path $dir 'AGENTS.md'
if (-not (Test-Path $csprojPath) -or -not (Test-Path $agentsPath)) {
    throw "get_sdk: Bring Engine SDK at $dir is incomplete (missing BringEngine.csproj or AGENTS.md)."
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$propsPath = Join-Path $repoRoot '.bring-sdk.props'
$escapedDir = [System.Security.SecurityElement]::Escape($dir)
$propsXml = @"
<Project>
  <PropertyGroup>
    <BringSdkDir>$escapedDir</BringSdkDir>
    <BringEngineDir>`$(BringSdkDir)</BringEngineDir>
  </PropertyGroup>
</Project>
"@

Set-Content -Path $propsPath -Value $propsXml -Encoding UTF8
Write-Output $dir
