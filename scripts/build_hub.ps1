<#
.SYNOPSIS
    Publishes SensorHub as a self-contained single-file ReadyToRun desktop package,
    creates a deterministic release archive + SHA256SUMS.txt, prunes older local versions
    for the target runtime in dist/hub/ so only the latest version is retained, and
    optionally updates catalog/manifest.json's hub entry.
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/build_hub.ps1 -UpdateManifest
#>
[CmdletBinding()]
param(
    [string]$Version = '',

    [ValidateSet('win-x64', 'win-arm64', 'linux-x64', 'osx-arm64')]
    [string]$Runtime = 'win-x64',

    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [string]$RepoOwner = 'bratyxd',

    [string]$RepoName = 'sensor-games',

    [string]$OutDir = 'dist/hub',

    [switch]$UpdateManifest,

    [switch]$SkipTests
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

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

function Write-Utf8NoBomAtomic {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Content
    )
    $parent = Split-Path -Parent $Path
    if (-not [string]::IsNullOrEmpty($parent) -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Force -Path $parent | Out-Null
    }
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $tmpPath = "$Path.tmp.$PID"
    try {
        [System.IO.File]::WriteAllText($tmpPath, $Content, $utf8NoBom)
        if (Test-Path -LiteralPath $Path) {
            [System.IO.File]::Replace($tmpPath, $Path, [System.Management.Automation.Language.NullString]::Value)
        }
        else {
            [System.IO.File]::Move($tmpPath, $Path)
        }
    }
    finally {
        if (Test-Path -LiteralPath $tmpPath) {
            Remove-Item -LiteralPath $tmpPath -Force -ErrorAction SilentlyContinue
        }
    }
}

function Escape-JsonString {
    param([AllowEmptyString()][string]$Value)
    if ($null -eq $Value) { return '""' }
    $sb = New-Object System.Text.StringBuilder($Value.Length + 2)
    [void]$sb.Append('"')
    for ($i = 0; $i -lt $Value.Length; $i++) {
        $c = $Value[$i]
        $code = [int][char]$c
        switch ($c) {
            '"'  { [void]$sb.Append('\"') }
            '\'  { [void]$sb.Append('\\') }
            "`b" { [void]$sb.Append('\b') }
            "`f" { [void]$sb.Append('\f') }
            "`n" { [void]$sb.Append('\n') }
            "`r" { [void]$sb.Append('\r') }
            "`t" { [void]$sb.Append('\t') }
            default {
                if ($code -lt 0x20) {
                    [void]$sb.AppendFormat('\u{0:x4}', $code)
                }
                else {
                    [void]$sb.Append($c)
                }
            }
        }
    }
    [void]$sb.Append('"')
    return $sb.ToString()
}

function ConvertTo-CanonicalJson {
    param(
        [AllowNull()]$Value,
        [int]$IndentLevel = 0
    )
    $indent = '  ' * $IndentLevel
    $childIndent = '  ' * ($IndentLevel + 1)

    if ($null -eq $Value) { return 'null' }
    if ($Value -is [bool]) { if ($Value) { return 'true' } else { return 'false' } }
    if ($Value -is [string]) { return (Escape-JsonString -Value $Value) }
    if ($Value -is [byte] -or $Value -is [int16] -or $Value -is [int32] -or $Value -is [int64] -or
        $Value -is [uint16] -or $Value -is [uint32] -or $Value -is [uint64] -or
        $Value -is [single] -or $Value -is [double] -or $Value -is [decimal]) {
        return ([System.Convert]::ToString($Value, [System.Globalization.CultureInfo]::InvariantCulture))
    }
    if ($Value -is [System.Collections.IDictionary]) {
        $keys = @($Value.Keys)
        if ($keys.Count -eq 0) { return '{}' }
        $lines = New-Object System.Collections.Generic.List[string]
        foreach ($k in $keys) {
            $kJson = Escape-JsonString -Value ([string]$k)
            $vJson = ConvertTo-CanonicalJson -Value $Value[$k] -IndentLevel ($IndentLevel + 1)
            $lines.Add("$childIndent$kJson`: $vJson")
        }
        return "{`n" + ($lines -join ",`n") + "`n$indent}"
    }
    if ($Value -is [System.Collections.IEnumerable]) {
        $items = New-Object System.Collections.Generic.List[object]
        foreach ($item in $Value) { $items.Add($item) }
        if ($items.Count -eq 0) { return '[]' }
        $allPrimitives = $true
        foreach ($item in $items) {
            if ($item -is [System.Collections.IDictionary] -or (($item -is [System.Collections.IEnumerable]) -and -not ($item -is [string]))) {
                $allPrimitives = $false
                break
            }
        }
        if ($allPrimitives) {
            $parts = New-Object System.Collections.Generic.List[string]
            foreach ($item in $items) {
                $parts.Add((ConvertTo-CanonicalJson -Value $item -IndentLevel ($IndentLevel + 1)))
            }
            $inline = '[' + ($parts -join ', ') + ']'
            if ($inline.Length -le 96) { return $inline }
        }
        $lines = New-Object System.Collections.Generic.List[string]
        foreach ($item in $items) {
            $vJson = ConvertTo-CanonicalJson -Value $item -IndentLevel ($IndentLevel + 1)
            $lines.Add("$childIndent$vJson")
        }
        return "[`n" + ($lines -join ",`n") + "`n$indent]"
    }
    return (Escape-JsonString -Value ([string]$Value))
}

function Get-RelativePosixPath {
    param(
        [Parameter(Mandatory = $true)][string]$BaseDir,
        [Parameter(Mandatory = $true)][string]$FullPath
    )
    $baseFull = [System.IO.Path]::GetFullPath($BaseDir).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $targetFull = [System.IO.Path]::GetFullPath($FullPath)
    if (-not $targetFull.StartsWith($baseFull, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Path '$targetFull' is outside base directory '$baseFull'."
    }
    return $targetFull.Substring($baseFull.Length).Replace('\', '/')
}

function Get-Sha256Hex {
    param([Parameter(Mandatory = $true)][string]$FilePath)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $stream = [System.IO.File]::OpenRead($FilePath)
        try {
            $hashBytes = $sha.ComputeHash($stream)
            return ([System.BitConverter]::ToString($hashBytes).Replace('-', '').ToLowerInvariant())
        }
        finally {
            $stream.Dispose()
        }
    }
    finally {
        $sha.Dispose()
    }
}

function New-DeterministicZip {
    param(
        [Parameter(Mandatory = $true)][string]$SourceDir,
        [Parameter(Mandatory = $true)][string]$ZipPath
    )
    $parent = Split-Path -Parent $ZipPath
    if (-not [string]::IsNullOrEmpty($parent) -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Force -Path $parent | Out-Null
    }
    $entries = New-Object System.Collections.Generic.List[object]
    foreach ($file in @(Get-ChildItem -LiteralPath $SourceDir -Recurse -File -ErrorAction SilentlyContinue)) {
        if ($null -eq $file) { continue }
        $rel = Get-RelativePosixPath -BaseDir $SourceDir -FullPath $file.FullName
        $entries.Add([PSCustomObject]@{
            RelPath  = $rel
            FullPath = $file.FullName
        })
    }
    $sortedEntries = @($entries | Sort-Object -Property @{ Expression = { $_.RelPath } } -CaseSensitive)
    $fixedTimestamp = New-Object System.DateTimeOffset(2020, 1, 1, 0, 0, 0, [System.TimeSpan]::Zero)
    $tmpZip = "$ZipPath.tmp.$PID"
    if (Test-Path -LiteralPath $tmpZip) { Remove-Item -LiteralPath $tmpZip -Force }

    try {
        $fs = New-Object System.IO.FileStream($tmpZip, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
        try {
            $zip = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create, $false)
            try {
                foreach ($item in $sortedEntries) {
                    $zipEntry = $zip.CreateEntry($item.RelPath, [System.IO.Compression.CompressionLevel]::Optimal)
                    $zipEntry.LastWriteTime = $fixedTimestamp
                    $entryStream = $zipEntry.Open()
                    try {
                        $inStream = [System.IO.File]::OpenRead($item.FullPath)
                        try { $inStream.CopyTo($entryStream) } finally { $inStream.Dispose() }
                    }
                    finally { $entryStream.Dispose() }
                }
            }
            finally { $zip.Dispose() }
        }
        finally { $fs.Dispose() }

        if (Test-Path -LiteralPath $ZipPath) { Remove-Item -LiteralPath $ZipPath -Force }
        [System.IO.File]::Move($tmpZip, $ZipPath)
    }
    finally {
        if (Test-Path -LiteralPath $tmpZip) { Remove-Item -LiteralPath $tmpZip -Force -ErrorAction SilentlyContinue }
    }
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
        Write-Host '[build_hub] Fetching Bring Engine SDK via scripts/get_sdk.ps1...'
        & $getSdk | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "scripts/get_sdk.ps1 failed with exit code $LASTEXITCODE."
        }
    }
}

function Get-HubVersionFromSource {
    param([Parameter(Mandatory = $true)][string]$RepoRoot)

    $candidates = @(
        (Join-PathSegments $RepoRoot @('hub', 'SensorHub', 'Core', 'HubVersion.cs')),
        (Join-PathSegments $RepoRoot @('hub', 'SensorHub', 'HubVersion.cs'))
    )
    foreach ($file in $candidates) {
        if (Test-Path -LiteralPath $file) {
            $text = Get-Content -LiteralPath $file -Raw -Encoding UTF8
            $m = [regex]::Match($text, '(?:Current|Version)\s*=\s*"([^"]+)"')
            if ($m.Success) {
                return $m.Groups[1].Value.Trim()
            }
        }
    }
    return $null
}

function ConvertTo-OrderedValue {
    param([AllowNull()]$InputObj)
    if ($null -eq $InputObj) { return $null }
    if ($InputObj -is [string] -or $InputObj -is [bool] -or $InputObj -is [ValueType]) {
        return $InputObj
    }
    if ($InputObj -is [System.Collections.IEnumerable]) {
        $list = New-Object System.Collections.Generic.List[object]
        foreach ($el in $InputObj) {
            $list.Add((ConvertTo-OrderedValue -InputObj $el))
        }
        return ,$list
    }
    $dict = [ordered]@{}
    foreach ($prop in $InputObj.PSObject.Properties) {
        $dict[$prop.Name] = ConvertTo-OrderedValue -InputObj $prop.Value
    }
    return $dict
}

function Remove-StaleHubArtifacts {
    param(
        [Parameter(Mandatory = $true)][string]$OutDirPath,
        [Parameter(Mandatory = $true)][string]$KeepDirName,
        [Parameter(Mandatory = $true)][string]$KeepZipName,
        [Parameter(Mandatory = $true)][string]$RuntimeId
    )

    $escapedRuntime = [regex]::Escape($RuntimeId)
    $dirPattern = "^SensorHub-v[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?-$escapedRuntime$"
    $zipPattern = "^sensor-hub-v[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?-$escapedRuntime\.zip$"
    $pruned = New-Object System.Collections.Generic.List[string]

    foreach ($dir in @(Get-ChildItem -LiteralPath $OutDirPath -Directory -ErrorAction SilentlyContinue | Sort-Object -Property Name)) {
        if ($null -eq $dir) { continue }
        if ($dir.Name -ieq $KeepDirName) { continue }
        if ($dir.Name -match $dirPattern) {
            Remove-Item -LiteralPath $dir.FullName -Recurse -Force
            $pruned.Add("$($dir.Name)/")
        }
    }

    foreach ($file in @(Get-ChildItem -LiteralPath $OutDirPath -File -ErrorAction SilentlyContinue | Sort-Object -Property Name)) {
        if ($null -eq $file) { continue }
        if ($file.Name -ieq $KeepZipName) { continue }
        if ($file.Name -match $zipPattern) {
            Remove-Item -LiteralPath $file.FullName -Force
            $pruned.Add($file.Name)
        }
    }

    foreach ($name in $pruned) {
        Write-Host "[build_hub] Pruned older artifact: $name"
    }
}

# --- Main ---

$repoRoot = Split-Path -Parent $PSScriptRoot
Ensure-BringSdk -RepoRoot $repoRoot

$hubCsproj = Join-PathSegments $repoRoot @('hub', 'SensorHub', 'SensorHub.csproj')
if (-not (Test-Path -LiteralPath $hubCsproj)) {
    throw "SensorHub project not found: '$hubCsproj'."
}

$sourceVersion = Get-HubVersionFromSource -RepoRoot $repoRoot
if ([string]::IsNullOrWhiteSpace($Version)) {
    if ([string]::IsNullOrWhiteSpace($sourceVersion)) {
        throw 'Unable to determine Hub version from HubVersion.cs and -Version was not specified.'
    }
    $Version = $sourceVersion
}
else {
    $Version = $Version.Trim().TrimStart('v')
    if (-not [string]::IsNullOrWhiteSpace($sourceVersion) -and ($sourceVersion -cne $Version)) {
        throw "Requested -Version '$Version' does not match HubVersion.cs ('$sourceVersion'). Update HubVersion.cs before releasing."
    }
}

Write-Host "[build_hub] Building SensorHub v$Version ($Runtime, $Configuration)..."

# Optional Hub unit test gate
$hubTestsProj = Join-PathSegments $repoRoot @('tests', 'SensorHub.Tests', 'SensorHub.Tests.csproj')
if (-not $SkipTests -and (Test-Path -LiteralPath $hubTestsProj)) {
    Write-Host '[build_hub] Running SensorHub.Tests...'
    & dotnet test $hubTestsProj -c $Configuration --nologo --verbosity normal
    if ($LASTEXITCODE -ne 0) {
        throw "SensorHub.Tests failed with exit code $LASTEXITCODE."
    }
}

$resolvedOutDir = if ([System.IO.Path]::IsPathRooted($OutDir)) {
    $OutDir
}
else {
    Join-Path $repoRoot ($OutDir.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
}
if (-not (Test-Path -LiteralPath $resolvedOutDir)) {
    New-Item -ItemType Directory -Force -Path $resolvedOutDir | Out-Null
}

$publishDirName = "SensorHub-v$Version-$Runtime"
$publishDir = Join-Path $resolvedOutDir $publishDirName
if (Test-Path -LiteralPath $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}

Write-Host "[build_hub] Publishing self-contained single-file ReadyToRun -> '$publishDir'..."
& dotnet publish $hubCsproj `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:PublishReadyToRun=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $publishDir `
    --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed for SensorHub (exit code $LASTEXITCODE)."
}

# Remove any leftover debug symbols
Get-ChildItem -LiteralPath $publishDir -Recurse -Filter '*.pdb' -File -ErrorAction SilentlyContinue | Remove-Item -Force

$exeName = if ($Runtime.StartsWith('win-')) { 'SensorHub.exe' } else { 'SensorHub' }
$exePath = Join-Path $publishDir $exeName
if (-not (Test-Path -LiteralPath $exePath)) {
    throw "Expected published executable not found: '$exePath'."
}

$publishedFiles = @(Get-ChildItem -LiteralPath $publishDir -Recurse -File | Sort-Object -Property FullName)
Write-Host "[build_hub] Published $($publishedFiles.Count) file(s) into '$publishDir'."

$zipName = "sensor-hub-v$Version-$Runtime.zip"
$zipPath = Join-Path $resolvedOutDir $zipName
Write-Host "[build_hub] Creating deterministic archive '$zipPath'..."
New-DeterministicZip -SourceDir $publishDir -ZipPath $zipPath

$sha256 = Get-Sha256Hex -FilePath $zipPath
$sizeBytes = [int64](Get-Item -LiteralPath $zipPath).Length

$shaSumsPath = Join-Path $resolvedOutDir 'SHA256SUMS.txt'
Write-Utf8NoBomAtomic -Path $shaSumsPath -Content ("$sha256  $zipName`n")

if (-not (Test-Path -LiteralPath $publishDir -PathType Container) -or
    -not (Test-Path -LiteralPath $zipPath -PathType Leaf) -or
    $sizeBytes -le 0 -or
    -not (Test-Path -LiteralPath $shaSumsPath -PathType Leaf) -or
    $sha256 -notmatch '^[0-9a-f]{64}$') {
    throw "Release artifact verification failed under '$resolvedOutDir'; skipping pruning of older versions."
}

Remove-StaleHubArtifacts `
    -OutDirPath $resolvedOutDir `
    -KeepDirName $publishDirName `
    -KeepZipName $zipName `
    -RuntimeId $Runtime

$publishedAt = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
$downloadUrl = "https://github.com/$RepoOwner/$RepoName/releases/download/hub-v$Version/$zipName"
$releaseNotesUrl = "https://github.com/$RepoOwner/$RepoName/releases/tag/hub-v$Version"

if ($UpdateManifest) {
    $manifestPath = Join-PathSegments $repoRoot @('catalog', 'manifest.json')
    $schemaVersion = 1
    $gamesList = New-Object System.Collections.Generic.List[object]

    if (Test-Path -LiteralPath $manifestPath) {
        $existingRaw = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8
        if (-not [string]::IsNullOrWhiteSpace($existingRaw)) {
            $existing = $existingRaw | ConvertFrom-Json
            if ($null -ne $existing.PSObject.Properties['schemaVersion'] -and $null -ne $existing.schemaVersion) {
                $schemaVersion = [int]$existing.schemaVersion
            }
            if ($null -ne $existing.PSObject.Properties['games'] -and $null -ne $existing.games) {
                foreach ($g in @($existing.games)) {
                    $gamesList.Add((ConvertTo-OrderedValue -InputObj $g))
                }
            }
        }
    }

    $manifestDoc = [ordered]@{
        schemaVersion = $schemaVersion
        generatedAt   = $publishedAt
        hub           = [ordered]@{
            version         = $Version
            sha256          = $sha256
            sizeBytes       = $sizeBytes
            downloadUrl     = $downloadUrl
            releaseNotesUrl = $releaseNotesUrl
            publishedAt     = $publishedAt
        }
        games         = $gamesList
    }

    $jsonText = (ConvertTo-CanonicalJson -Value $manifestDoc) + "`n"
    Write-Utf8NoBomAtomic -Path $manifestPath -Content $jsonText
    Write-Host "[build_hub] Updated catalog/manifest.json hub entry (v$Version)."
}

Write-Host '[build_hub] Done!'
Write-Host "  Publish dir : $publishDir"
Write-Host "  Archive     : $zipPath ($sizeBytes bytes)"
Write-Host "  SHA-256     : $sha256"
Write-Host "  Checksums   : $shaSumsPath"
Write-Host "  Download URL: $downloadUrl"
