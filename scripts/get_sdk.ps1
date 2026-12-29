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

$verText = (& dotnet --version).Trim()
if ($LASTEXITCODE -ne 0 -or -not $verText) {
    throw "get_sdk: failed to query 'dotnet --version'."
}

$major = [int](($verText -split '\.')[0])
if ($major -lt 10) {
    throw "get_sdk: .NET 10+ SDK required, found $verText."
}

$userHome = if ($env:USERPROFILE) { $env:USERPROFILE } else { $HOME }
$dir = Join-Path $userHome ".bring\sdk\$Version"

if (-not (Test-Path (Join-Path $dir 'src\BringEngine\BringEngine.csproj'))) {
    $gh = Get-Command gh -ErrorAction SilentlyContinue
    if (-not $gh) {
        throw "get_sdk: 'gh' CLI not found on PATH and Bring Engine SDK $Version is not cached at $dir."
    }

    $tmp = Join-Path ([IO.Path]::GetTempPath()) "bring-sdk-$Version-$PID"
    New-Item -ItemType Directory -Force $tmp | Out-Null
    try {
        Write-Host "Downloading Bring Engine SDK $Version from $repo..."
        & gh release download $Version -R $repo -p 'bring-sdk-*.zip' -D $tmp --clobber
        if ($LASTEXITCODE -ne 0) {
            throw "get_sdk: failed to download bring-sdk-*.zip for release $Version from $repo."
        }

        $zip = (Get-ChildItem $tmp -Filter '*.zip' | Select-Object -First 1).FullName
        if (-not $zip) {
            throw "get_sdk: downloaded archive not found in $tmp."
        }

        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $extractDir = Join-Path $tmp 'extract'
        [System.IO.Compression.ZipFile]::ExtractToDirectory($zip, $extractDir)

        # The zip holds one top-level folder (bring-sdk-<tag>): that folder is the SDK root.
        $inner = (Get-ChildItem $extractDir -Directory | Select-Object -First 1).FullName
        if (-not $inner) {
            $inner = $extractDir
        }

        if (Test-Path $dir) {
            Remove-Item -Recurse -Force $dir
        }

        New-Item -ItemType Directory -Force (Split-Path $dir) | Out-Null
        Move-Item $inner $dir
    }
    finally {
        if (Test-Path $tmp) {
            Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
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
