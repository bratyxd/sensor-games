<#
.SYNOPSIS
    Verifies a Sensor Wall game plugin's SimTests suite passes, exports the plugin archive
    and catalog metadata (keeping only the latest local version in dist/games/), stages
    SHA256SUMS.txt in a temporary directory, and creates or updates the GitHub Release
    (game-<slug>-v<version>) with the zip and SHA256SUMS.txt.
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/publish_game.ps1 -Game target-pop -DryRun
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/publish_game.ps1 -Game target-pop
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[a-z0-9][a-z0-9_-]*$')]
    [string]$Game,

    [string]$RepoOwner = 'bratyxd',

    [string]$RepoName = 'sensor-games',

    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [string]$OutDir = 'dist/games',

    [switch]$SkipManifestUpdate,

    [switch]$DryRun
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

function Write-Utf8NoBom {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Content
    )
    $parent = Split-Path -Parent $Path
    if (-not [string]::IsNullOrEmpty($parent) -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Force -Path $parent | Out-Null
    }
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($Path, $Content, $utf8NoBom)
}

function Find-SimTestsProject {
    param([Parameter(Mandatory = $true)][string]$GameDir)

    $candidates = @(
        (Join-PathSegments $GameDir @('tests', 'SimTests', 'SimTests.csproj')),
        (Join-PathSegments $GameDir @('tests', 'SimTests.csproj'))
    )
    foreach ($cand in $candidates) {
        if (Test-Path -LiteralPath $cand -PathType Leaf) {
            return $cand
        }
    }

    $testsRoot = Join-Path $GameDir 'tests'
    if (Test-Path -LiteralPath $testsRoot) {
        $found = Get-ChildItem -LiteralPath $testsRoot -Recurse -Filter '*SimTests*.csproj' -File | Select-Object -First 1
        if ($null -ne $found) {
            return $found.FullName
        }
    }
    return $null
}

function Ensure-BringSdk {
    param([Parameter(Mandatory = $true)][string]$RepoRoot)

    $propsPath = Join-Path $RepoRoot '.bring-sdk.props'
    $getSdkScript = Join-PathSegments $RepoRoot @('scripts', 'get_sdk.ps1')

    $sdkValid = $false
    if (Test-Path -LiteralPath $propsPath) {
        try {
            [xml]$xml = Get-Content -LiteralPath $propsPath -Raw
            $node = $xml.SelectSingleNode('//BringSdkDir')
            if ($null -ne $node -and -not [string]::IsNullOrWhiteSpace($node.InnerText)) {
                $candidate = $node.InnerText.Trim()
                if (Test-Path -LiteralPath (Join-PathSegments $candidate @('src', 'BringEngine', 'BringEngine.csproj'))) {
                    $sdkValid = $true
                }
            }
        }
        catch {
            $sdkValid = $false
        }
    }

    if (-not $sdkValid) {
        if (-not (Test-Path -LiteralPath $getSdkScript)) {
            throw "Bring SDK is not configured (.bring-sdk.props missing) and '$getSdkScript' was not found."
        }
        Write-Host '[publish_game] .bring-sdk.props missing or invalid; running scripts/get_sdk.ps1...'
        & $getSdkScript | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "scripts/get_sdk.ps1 failed with exit code $LASTEXITCODE."
        }
    }
}

# --- Main ---

$repoRoot = Split-Path -Parent $PSScriptRoot
$gameDir = Join-PathSegments $repoRoot @('games', $Game)
$gameJsonPath = Join-Path $gameDir 'game.json'
if (-not (Test-Path -LiteralPath $gameJsonPath)) {
    throw "Game manifest not found: '$gameJsonPath'."
}

$manifest = (Get-Content -LiteralPath $gameJsonPath -Raw -Encoding UTF8) | ConvertFrom-Json
$gameId = ([string]$manifest.id).Trim()
$gameName = ([string]$manifest.name).Trim()
$gameVersion = ([string]$manifest.version).Trim()
if ($gameId -cne $Game) {
    throw "game.json 'id' ('$gameId') does not match -Game '$Game'."
}
if ([string]::IsNullOrWhiteSpace($gameVersion)) {
    throw "game.json is missing required 'version'."
}

# Ensure Bring Engine SDK is cached & .bring-sdk.props is present before running SimTests on fresh checkouts
Ensure-BringSdk -RepoRoot $repoRoot

# 1. Verify SimTests passes for <slug> BEFORE export_game.ps1 so failing simulations never dirty catalog/
Write-Host "[publish_game] Step 1/3: Running SimTests for '$Game'..."
$simTestsProj = Find-SimTestsProject -GameDir $gameDir
if (-not $simTestsProj) {
    throw "SimTests project not found under '$gameDir\tests' (expected tests/SimTests/SimTests.csproj or tests/SimTests.csproj)."
}

$simTestsRaw = Get-Content -LiteralPath $simTestsProj -Raw -Encoding UTF8
$isTestSdkProject = $simTestsRaw -match 'Microsoft\.NET\.Test\.Sdk' -or $simTestsRaw -match '<PackageReference\s+Include="xunit'
if ($isTestSdkProject) {
    & dotnet test $simTestsProj -c $Configuration --nologo --verbosity normal
}
else {
    & dotnet run --project $simTestsProj -c $Configuration --nologo
}
if ($LASTEXITCODE -ne 0) {
    throw "SimTests failed for '$Game' ('$simTestsProj', exit code $LASTEXITCODE)."
}

# 2. Run export_game.ps1
$exportScript = Join-PathSegments $repoRoot @('scripts', 'export_game.ps1')
if (-not (Test-Path -LiteralPath $exportScript)) {
    throw "Export script not found: '$exportScript'."
}

Write-Host "[publish_game] Step 2/3: Exporting '$Game' v$gameVersion..."
$exportParams = @{
    Game          = $Game
    RepoOwner     = $RepoOwner
    RepoName      = $RepoName
    Configuration = $Configuration
    OutDir        = $OutDir
}
if ($SkipManifestUpdate) {
    $exportParams['SkipManifestUpdate'] = $true
}
& $exportScript @exportParams
if ($LASTEXITCODE -ne 0) {
    throw "export_game.ps1 failed for '$Game' (exit code $LASTEXITCODE)."
}

# 3. Prepare release assets (zip + SHA256SUMS.txt)
$resolvedOutDir = if ([System.IO.Path]::IsPathRooted($OutDir)) {
    $OutDir
}
else {
    Join-Path $repoRoot ($OutDir.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
}

$zipName = "$Game-v$gameVersion.zip"
$zipPath = Join-Path $resolvedOutDir $zipName
$shaPath = Join-Path $resolvedOutDir "$Game-v$gameVersion.sha256"

if (-not (Test-Path -LiteralPath $zipPath)) {
    throw "Expected exported archive not found: '$zipPath'."
}
if (-not (Test-Path -LiteralPath $shaPath)) {
    throw "Expected SHA-256 file not found: '$shaPath'."
}

$sha256 = (Get-Content -LiteralPath $shaPath -Raw -Encoding UTF8).Trim().ToLowerInvariant()
if ($sha256 -notmatch '^[0-9a-f]{64}$') {
    throw "Invalid SHA-256 hash in '$shaPath': '$sha256'."
}

# Prune any leftover <Game>-v*-release directories under dist/games/
$escapedSlug = [regex]::Escape($Game)
$staleReleasePattern = "^$escapedSlug-v[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?-release$"
foreach ($dir in @(Get-ChildItem -LiteralPath $resolvedOutDir -Directory -ErrorAction SilentlyContinue | Sort-Object -Property Name)) {
    if ($null -eq $dir) { continue }
    if ($dir.Name -match $staleReleasePattern) {
        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
        Write-Host "[publish_game] Pruned stale release staging dir: $($dir.Name)/"
    }
}

$releaseStageDir = Join-Path ([System.IO.Path]::GetTempPath()) ("sensor-release-$Game-v$gameVersion-$PID-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force -Path $releaseStageDir | Out-Null

try {
    $shaSumsPath = Join-Path $releaseStageDir 'SHA256SUMS.txt'
    Write-Utf8NoBom -Path $shaSumsPath -Content ("$sha256  $zipName`n")

    $repoSlug = "$RepoOwner/$RepoName"
    $tag = "game-$Game-v$gameVersion"
    $title = "$gameName v$gameVersion"
    $notes = @"
Sensor Wall game plugin release for **$gameName** (``$Game``) v$gameVersion.

- **Archive**: ``$zipName``
- **SHA-256**: ``$sha256``
- **Catalog**: ``https://$RepoOwner.github.io/$RepoName/manifest.json``
"@

    if ($DryRun) {
        Write-Host '[publish_game] Step 3/3: [DRY RUN] Would publish GitHub Release:'
        Write-Host "  Repository : $repoSlug"
        Write-Host "  Tag        : $tag"
        Write-Host "  Title      : $title"
        Write-Host "  Assets     :"
        Write-Host "    - $zipPath"
        Write-Host "    - SHA256SUMS.txt (staged temporarily during publish)"
        Write-Host "  SHA-256    : $sha256"
        Write-Host '  Command    :'
        Write-Host "    gh release create `"$tag`" `"$zipPath`" `"$shaSumsPath`" -R `"$repoSlug`" --title `"$title`""
        Write-Host '[publish_game] Dry run completed successfully.'
    }
    else {
        $gh = Get-Command gh -ErrorAction SilentlyContinue
        if (-not $gh) {
            throw "GitHub CLI ('gh') not found on PATH. Install gh or run with -DryRun."
        }

        Write-Host "[publish_game] Step 3/3: Publishing GitHub Release '$tag' on '$repoSlug'..."
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        & gh release view $tag -R $repoSlug 1>$null 2>$null
        $releaseExists = ($LASTEXITCODE -eq 0)
        $ErrorActionPreference = $prevEap

        if ($releaseExists) {
            Write-Host "[publish_game] Release '$tag' already exists; uploading assets with --clobber..."
            & gh release upload $tag $zipPath $shaSumsPath -R $repoSlug --clobber
            if ($LASTEXITCODE -ne 0) {
                throw "gh release upload failed for '$tag' (exit code $LASTEXITCODE)."
            }
        }
        else {
            & gh release create $tag $zipPath $shaSumsPath -R $repoSlug --title $title --notes $notes
            if ($LASTEXITCODE -ne 0) {
                throw "gh release create failed for '$tag' (exit code $LASTEXITCODE)."
            }
        }

        Write-Host "[publish_game] Published '$tag' successfully!"
        if (-not $SkipManifestUpdate) {
            Write-Host '[publish_game] Next step: commit and push catalog/manifest.json and catalog/thumbnails/ to update GitHub Pages.'
        }
    }
}
finally {
    if (Test-Path -LiteralPath $releaseStageDir) {
        Remove-Item -LiteralPath $releaseStageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
