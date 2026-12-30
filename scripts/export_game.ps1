<#
.SYNOPSIS
    Builds, validates, packs, and exports a Sensor Wall game plugin into a deterministic
    release archive, prunes older local versions of that game in dist/games/ so only the
    latest version is retained, copies its catalog thumbnail, and updates catalog/manifest.json.
.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File scripts/export_game.ps1 -Game target-pop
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

    [switch]$SkipManifestUpdate
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$LooseTextureExtensions = @('.png', '.jpg', '.jpeg', '.bmp', '.tga')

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

    if ($null -eq $Value) {
        return 'null'
    }
    if ($Value -is [bool]) {
        if ($Value) { return 'true' } else { return 'false' }
    }
    if ($Value -is [string]) {
        return (Escape-JsonString -Value $Value)
    }
    if ($Value -is [byte] -or $Value -is [int16] -or $Value -is [int32] -or $Value -is [int64] -or
        $Value -is [uint16] -or $Value -is [uint32] -or $Value -is [uint64]) {
        return ([System.Convert]::ToString($Value, [System.Globalization.CultureInfo]::InvariantCulture))
    }
    if ($Value -is [single] -or $Value -is [double] -or $Value -is [decimal]) {
        return ([System.Convert]::ToString($Value, [System.Globalization.CultureInfo]::InvariantCulture))
    }
    if ($Value -is [System.Collections.IDictionary]) {
        $keys = @($Value.Keys)
        if ($keys.Count -eq 0) {
            return '{}'
        }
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
        foreach ($item in $Value) {
            $items.Add($item)
        }
        if ($items.Count -eq 0) {
            return '[]'
        }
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
            if ($inline.Length -le 96) {
                return $inline
            }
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

function Resolve-BringSdkDir {
    param([Parameter(Mandatory = $true)][string]$RepoRoot)

    $propsPath = Join-Path $RepoRoot '.bring-sdk.props'
    $getSdkScript = Join-PathSegments $RepoRoot @('scripts', 'get_sdk.ps1')

    $sdkDir = $null
    if (Test-Path -LiteralPath $propsPath) {
        try {
            [xml]$xml = Get-Content -LiteralPath $propsPath -Raw
            $node = $xml.SelectSingleNode('//BringSdkDir')
            if ($null -ne $node -and -not [string]::IsNullOrWhiteSpace($node.InnerText)) {
                $candidate = $node.InnerText.Trim()
                if (Test-Path -LiteralPath (Join-PathSegments $candidate @('src', 'BringEngine', 'BringEngine.csproj'))) {
                    $sdkDir = $candidate
                }
            }
        }
        catch {
            $sdkDir = $null
        }
    }

    if (-not $sdkDir) {
        if (-not (Test-Path -LiteralPath $getSdkScript)) {
            throw "Bring SDK is not configured (.bring-sdk.props missing) and '$getSdkScript' was not found."
        }
        Write-Host '[export_game] .bring-sdk.props missing or invalid; running scripts/get_sdk.ps1...'
        $output = & $getSdkScript
        if ($LASTEXITCODE -ne 0) {
            throw "scripts/get_sdk.ps1 failed with exit code $LASTEXITCODE."
        }
        $resolved = ($output | Select-Object -Last 1)
        if ($resolved) {
            $sdkDir = ([string]$resolved).Trim()
        }
    }

    if (-not $sdkDir -and (Test-Path -LiteralPath $propsPath)) {
        [xml]$xml = Get-Content -LiteralPath $propsPath -Raw
        $node = $xml.SelectSingleNode('//BringSdkDir')
        if ($null -ne $node) {
            $sdkDir = $node.InnerText.Trim()
        }
    }

    if (-not $sdkDir -or -not (Test-Path -LiteralPath (Join-PathSegments $sdkDir @('tools', 'BringPacker', 'BringPacker.csproj')))) {
        throw "Bring Engine SDK directory is invalid or missing BringPacker: '$sdkDir'."
    }
    return $sdkDir
}

function Assert-NoLooseTextures {
    param(
        [Parameter(Mandatory = $true)][string]$DirectoryPath,
        [Parameter(Mandatory = $true)][string]$ContextLabel
    )
    if (-not (Test-Path -LiteralPath $DirectoryPath)) {
        return
    }
    $offenders = New-Object System.Collections.Generic.List[string]
    $files = @(Get-ChildItem -LiteralPath $DirectoryPath -Recurse -File -ErrorAction SilentlyContinue)
    foreach ($file in $files) {
        if ($null -eq $file) { continue }
        $ext = $file.Extension.ToLowerInvariant()
        if ($LooseTextureExtensions -contains $ext) {
            $offenders.Add($file.FullName)
        }
    }
    if ($offenders.Count -gt 0) {
        $list = ($offenders | ForEach-Object { "  - $_" }) -join "`n"
        throw "Loose image texture(s) forbidden in $ContextLabel (pack sprites into bundles/*.bpack via BringPacker instead):`n$list"
    }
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
    $allFiles = @(Get-ChildItem -LiteralPath $SourceDir -Recurse -File -ErrorAction SilentlyContinue)
    foreach ($file in $allFiles) {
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
    if (Test-Path -LiteralPath $tmpZip) {
        Remove-Item -LiteralPath $tmpZip -Force
    }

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
                        try {
                            $inStream.CopyTo($entryStream)
                        }
                        finally {
                            $inStream.Dispose()
                        }
                    }
                    finally {
                        $entryStream.Dispose()
                    }
                }
            }
            finally {
                $zip.Dispose()
            }
        }
        finally {
            $fs.Dispose()
        }

        if (Test-Path -LiteralPath $ZipPath) {
            Remove-Item -LiteralPath $ZipPath -Force
        }
        [System.IO.File]::Move($tmpZip, $ZipPath)
    }
    finally {
        if (Test-Path -LiteralPath $tmpZip) {
            Remove-Item -LiteralPath $tmpZip -Force -ErrorAction SilentlyContinue
        }
    }
}

function Get-OptionalStringProperty {
    param(
        [Parameter(Mandatory = $true)]$Obj,
        [Parameter(Mandatory = $true)][string]$Name,
        [string]$Default = ''
    )
    if ($null -eq $Obj) { return $Default }
    $prop = $Obj.PSObject.Properties[$Name]
    if ($null -eq $prop -or $null -eq $prop.Value) { return $Default }
    return ([string]$prop.Value).Trim()
}

function Get-OptionalInt64Property {
    param(
        [Parameter(Mandatory = $true)]$Obj,
        [Parameter(Mandatory = $true)][string]$Name,
        [int64]$Default = 0
    )
    if ($null -eq $Obj) { return $Default }
    $prop = $Obj.PSObject.Properties[$Name]
    if ($null -eq $prop -or $null -eq $prop.Value) { return $Default }
    return [int64]$prop.Value
}

function Get-OptionalStringArrayProperty {
    param(
        [Parameter(Mandatory = $true)]$Obj,
        [Parameter(Mandatory = $true)][string]$Name
    )
    $list = New-Object System.Collections.Generic.List[string]
    if ($null -ne $Obj) {
        $prop = $Obj.PSObject.Properties[$Name]
        if ($null -ne $prop -and $null -ne $prop.Value) {
            foreach ($item in @($prop.Value)) {
                if ($null -eq $item) { continue }
                $s = ([string]$item).Trim()
                if (-not [string]::IsNullOrEmpty($s)) {
                    $list.Add($s)
                }
            }
        }
    }
    return ,$list
}

function ConvertTo-OrderedGameEntry {
    param([Parameter(Mandatory = $true)]$SourceObj)

    $entry = [ordered]@{
        id               = Get-OptionalStringProperty -Obj $SourceObj -Name 'id'
        name             = Get-OptionalStringProperty -Obj $SourceObj -Name 'name'
        version          = Get-OptionalStringProperty -Obj $SourceObj -Name 'version'
        description      = Get-OptionalStringProperty -Obj $SourceObj -Name 'description'
        minHubVersion    = Get-OptionalStringProperty -Obj $SourceObj -Name 'minHubVersion' -Default '0.1.0'
        author           = Get-OptionalStringProperty -Obj $SourceObj -Name 'author'
        tags             = Get-OptionalStringArrayProperty -Obj $SourceObj -Name 'tags'
        entryType        = Get-OptionalStringProperty -Obj $SourceObj -Name 'entryType'
        entryDll         = Get-OptionalStringProperty -Obj $SourceObj -Name 'entryDll'
        expectedDllBytes = Get-OptionalInt64Property -Obj $SourceObj -Name 'expectedDllBytes'
        bundleFiles      = Get-OptionalStringArrayProperty -Obj $SourceObj -Name 'bundleFiles'
        sha256           = Get-OptionalStringProperty -Obj $SourceObj -Name 'sha256'
        sizeBytes        = Get-OptionalInt64Property -Obj $SourceObj -Name 'sizeBytes'
        downloadUrl      = Get-OptionalStringProperty -Obj $SourceObj -Name 'downloadUrl'
        thumbnailUrl     = Get-OptionalStringProperty -Obj $SourceObj -Name 'thumbnailUrl'
        publishedAt      = Get-OptionalStringProperty -Obj $SourceObj -Name 'publishedAt'
    }
    return $entry
}

function Remove-StaleGameArtifacts {
    param(
        [Parameter(Mandatory = $true)][string]$OutDirPath,
        [Parameter(Mandatory = $true)][string]$GameSlug,
        [Parameter(Mandatory = $true)][string]$KeepZipName,
        [Parameter(Mandatory = $true)][string]$KeepShaName
    )

    $escapedSlug = [regex]::Escape($GameSlug)
    $artifactPattern = "^$escapedSlug-v[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?(?:\.zip|\.sha256|-release)$"
    $pruned = New-Object System.Collections.Generic.List[string]

    foreach ($item in @(Get-ChildItem -LiteralPath $OutDirPath -ErrorAction SilentlyContinue | Sort-Object -Property Name)) {
        if ($null -eq $item) { continue }
        if ($item.Name -notmatch $artifactPattern) { continue }

        if ($item.PSIsContainer) {
            if ($item.Name.EndsWith('-release', [System.StringComparison]::OrdinalIgnoreCase)) {
                Remove-Item -LiteralPath $item.FullName -Recurse -Force
                $pruned.Add("$($item.Name)/")
            }
            continue
        }

        if ($item.Name -ieq $KeepZipName -or $item.Name -ieq $KeepShaName) {
            continue
        }

        if ($item.Name.EndsWith('.zip', [System.StringComparison]::OrdinalIgnoreCase) -or
            $item.Name.EndsWith('.sha256', [System.StringComparison]::OrdinalIgnoreCase)) {
            Remove-Item -LiteralPath $item.FullName -Force
            $pruned.Add($item.Name)
        }
    }

    foreach ($name in $pruned) {
        Write-Host "[export_game] Pruned older/stale artifact: $name"
    }
}

# --- Main ---

$repoRoot = Split-Path -Parent $PSScriptRoot
$gameDir = Join-PathSegments $repoRoot @('games', $Game)
if (-not (Test-Path -LiteralPath $gameDir)) {
    throw "Game directory not found: '$gameDir'."
}

$gameJsonPath = Join-Path $gameDir 'game.json'
if (-not (Test-Path -LiteralPath $gameJsonPath)) {
    throw "Game manifest not found: '$gameJsonPath'."
}

$gameManifestRaw = Get-Content -LiteralPath $gameJsonPath -Raw -Encoding UTF8
$gameManifest = $gameManifestRaw | ConvertFrom-Json

$gameId = Get-OptionalStringProperty -Obj $gameManifest -Name 'id'
$gameName = Get-OptionalStringProperty -Obj $gameManifest -Name 'name'
$gameVersion = Get-OptionalStringProperty -Obj $gameManifest -Name 'version'
$gameDescription = Get-OptionalStringProperty -Obj $gameManifest -Name 'description'
$entryType = Get-OptionalStringProperty -Obj $gameManifest -Name 'entryType'
$minHubVersion = Get-OptionalStringProperty -Obj $gameManifest -Name 'minHubVersion' -Default '0.1.0'
$gameAuthor = Get-OptionalStringProperty -Obj $gameManifest -Name 'author'
$gameTags = Get-OptionalStringArrayProperty -Obj $gameManifest -Name 'tags'
$gameThumbnailField = Get-OptionalStringProperty -Obj $gameManifest -Name 'thumbnail'

if ([string]::IsNullOrWhiteSpace($gameId)) { throw "game.json is missing required field 'id'." }
if ($gameId -cne $Game) { throw "game.json 'id' ('$gameId') does not match -Game slug ('$Game')." }
if ([string]::IsNullOrWhiteSpace($gameName)) { throw "game.json is missing required field 'name'." }
if ([string]::IsNullOrWhiteSpace($gameVersion)) { throw "game.json is missing required field 'version'." }
if ([string]::IsNullOrWhiteSpace($entryType)) { throw "game.json is missing required field 'entryType'." }

Write-Host "[export_game] Exporting '$gameName' ($gameId v$gameVersion)..."

# 1. Ensure Bring Engine SDK is available
$bringSdkDir = Resolve-BringSdkDir -RepoRoot $repoRoot
$bringPackerProj = Join-PathSegments $bringSdkDir @('tools', 'BringPacker', 'BringPacker.csproj')

# 2. Fail fast if loose image textures exist under assets/ or bundles/
$assetsDir = Join-Path $gameDir 'assets'
$bundlesDir = Join-Path $gameDir 'bundles'
Assert-NoLooseTextures -DirectoryPath $assetsDir -ContextLabel "games/$Game/assets"
Assert-NoLooseTextures -DirectoryPath $bundlesDir -ContextLabel "games/$Game/bundles"

# 3. Pack raw_assets/* bundles via BringPacker if present
$rawAssetsDir = Join-Path $gameDir 'raw_assets'
$bringPackerBuilt = $false
if (Test-Path -LiteralPath $rawAssetsDir) {
    $packDirs = @(Get-ChildItem -LiteralPath $rawAssetsDir -Directory | Where-Object {
        $_.Name -ne 'meta' -and (-not $_.Name.StartsWith('_')) -and
        (@(Get-ChildItem -LiteralPath $_.FullName -Recurse -File -ErrorAction SilentlyContinue).Count -gt 0)
    } | Sort-Object -Property Name)

    if ($packDirs.Count -gt 0) {
        if (-not (Test-Path -LiteralPath $bundlesDir)) {
            New-Item -ItemType Directory -Force -Path $bundlesDir | Out-Null
        }
        Write-Host "[export_game] Building BringPacker from '$bringPackerProj'..."
        & dotnet build $bringPackerProj -c Release --nologo -v minimal
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to build BringPacker (exit code $LASTEXITCODE)."
        }
        $bringPackerBuilt = $true

        foreach ($packDir in $packDirs) {
            $outPack = Join-Path $bundlesDir ($packDir.Name + '.bpack')
            Write-Host "[export_game] Packing raw_assets/$($packDir.Name) -> bundles/$($packDir.Name).bpack..."
            & dotnet run --project $bringPackerProj -c Release --no-build -- `
                --input $packDir.FullName `
                --output $outPack `
                --compression brotli
            if ($LASTEXITCODE -ne 0) {
                throw "BringPacker failed for '$($packDir.FullName)' (exit code $LASTEXITCODE)."
            }
        }
    }
}

# Re-check loose textures after packing
Assert-NoLooseTextures -DirectoryPath $assetsDir -ContextLabel "games/$Game/assets"
Assert-NoLooseTextures -DirectoryPath $bundlesDir -ContextLabel "games/$Game/bundles"

# 4. Locate and build game plugin .csproj
$candidateProjects = New-Object System.Collections.Generic.List[System.IO.FileInfo]
foreach ($p in @(Get-ChildItem -LiteralPath $gameDir -Filter '*.csproj' -File -ErrorAction SilentlyContinue)) {
    $candidateProjects.Add($p)
}
$srcDir = Join-Path $gameDir 'src'
if (Test-Path -LiteralPath $srcDir) {
    foreach ($p in @(Get-ChildItem -LiteralPath $srcDir -Filter '*.csproj' -File -ErrorAction SilentlyContinue)) {
        $candidateProjects.Add($p)
    }
}
if ($candidateProjects.Count -eq 0) {
    throw "No plugin .csproj found in '$gameDir' or '$srcDir'."
}
if ($candidateProjects.Count -gt 1) {
    $names = ($candidateProjects | ForEach-Object { $_.FullName }) -join ', '
    throw "Multiple plugin .csproj files found for '$Game': $names"
}
$gameCsproj = $candidateProjects[0].FullName
$gameCsprojDir = Split-Path -Parent $gameCsproj

[xml]$csprojXml = Get-Content -LiteralPath $gameCsproj -Raw
$asmNode = $csprojXml.SelectSingleNode('//AssemblyName')
$assemblyName = if ($null -ne $asmNode -and -not [string]::IsNullOrWhiteSpace($asmNode.InnerText)) {
    $asmNode.InnerText.Trim()
}
else {
    [System.IO.Path]::GetFileNameWithoutExtension($gameCsproj)
}

Write-Host "[export_game] Building plugin '$gameCsproj' ($Configuration)..."
& dotnet build $gameCsproj -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed for '$gameCsproj' (exit code $LASTEXITCODE)."
}

$preferredDll = Join-PathSegments $gameCsprojDir @('bin', $Configuration, 'net10.0', "$assemblyName.dll")
$pluginDllPath = $null
if (Test-Path -LiteralPath $preferredDll) {
    $pluginDllPath = $preferredDll
}
else {
    $binConfigDir = Join-PathSegments $gameCsprojDir @('bin', $Configuration)
    if (Test-Path -LiteralPath $binConfigDir) {
        $found = Get-ChildItem -LiteralPath $binConfigDir -Recurse -Filter "$assemblyName.dll" -File | Select-Object -First 1
        if ($null -ne $found) {
            $pluginDllPath = $found.FullName
        }
    }
}
if (-not $pluginDllPath -or -not (Test-Path -LiteralPath $pluginDllPath)) {
    throw "Compiled plugin assembly '$assemblyName.dll' not found under '$gameCsprojDir\bin\$Configuration'."
}

# Verify host assemblies were not accidentally copied (warn loudly if <Private>false</Private> missing)
$buildOutDir = Split-Path -Parent $pluginDllPath
foreach ($hostAsm in @('BringEngine.dll', 'SensorGame.Sdk.dll')) {
    if (Test-Path -LiteralPath (Join-Path $buildOutDir $hostAsm)) {
        Write-Warning "Found '$hostAsm' in build output '$buildOutDir'. Ensure ProjectReference sets <Private>false</Private>; excluding it from export archive."
    }
}

# 5. Stage clean export folder
$stageDir = Join-Path ([System.IO.Path]::GetTempPath()) "sensor-export-$Game-$PID"
if (Test-Path -LiteralPath $stageDir) {
    Remove-Item -LiteralPath $stageDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

$bundleFiles = New-Object System.Collections.Generic.List[string]
$entryDll = "$assemblyName.dll"
$expectedDllBytes = [int64]0

try {
    Copy-Item -LiteralPath $gameJsonPath -Destination (Join-Path $stageDir 'game.json') -Force
    $stagedDllPath = Join-Path $stageDir $entryDll
    Copy-Item -LiteralPath $pluginDllPath -Destination $stagedDllPath -Force
    $expectedDllBytes = [int64](Get-Item -LiteralPath $stagedDllPath).Length

    if (Test-Path -LiteralPath $assetsDir) {
        $stageAssetsDir = Join-Path $stageDir 'assets'
        $assetFiles = @(Get-ChildItem -LiteralPath $assetsDir -Recurse -File -ErrorAction SilentlyContinue)
        foreach ($file in $assetFiles) {
            if ($null -eq $file) { continue }
            if ($file.Name -ieq 'Thumbs.db' -or $file.Name -ieq '.DS_Store') {
                continue
            }
            $rel = Get-RelativePosixPath -BaseDir $assetsDir -FullPath $file.FullName
            $dest = Join-Path $stageAssetsDir ($rel.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
            $destParent = Split-Path -Parent $dest
            if (-not (Test-Path -LiteralPath $destParent)) {
                New-Item -ItemType Directory -Force -Path $destParent | Out-Null
            }
            Copy-Item -LiteralPath $file.FullName -Destination $dest -Force
        }
    }

    if (Test-Path -LiteralPath $bundlesDir) {
        $bpacks = @(Get-ChildItem -LiteralPath $bundlesDir -Recurse -Filter '*.bpack' -File | Sort-Object -Property FullName)
        if ($bpacks.Count -gt 0) {
            $stageBundlesDir = Join-Path $stageDir 'bundles'
            New-Item -ItemType Directory -Force -Path $stageBundlesDir | Out-Null
            foreach ($bpack in $bpacks) {
                $relInBundles = Get-RelativePosixPath -BaseDir $bundlesDir -FullPath $bpack.FullName
                $dest = Join-Path $stageBundlesDir ($relInBundles.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
                $destParent = Split-Path -Parent $dest
                if (-not (Test-Path -LiteralPath $destParent)) {
                    New-Item -ItemType Directory -Force -Path $destParent | Out-Null
                }
                Copy-Item -LiteralPath $bpack.FullName -Destination $dest -Force
                $bundleFiles.Add("bundles/$relInBundles")
            }
        }
    }

    $sortedBundles = @($bundleFiles | Sort-Object -CaseSensitive)
    $bundleFiles.Clear()
    foreach ($b in $sortedBundles) { $bundleFiles.Add($b) }

    # Enforce strict plugin hygiene on staged files
    $stagedFiles = @(Get-ChildItem -LiteralPath $stageDir -Recurse -File -ErrorAction SilentlyContinue)
    foreach ($sf in $stagedFiles) {
        if ($null -eq $sf) { continue }
        $name = $sf.Name
        if ($name -ieq 'BringEngine.dll' -or
            $name -ieq 'SensorGame.Sdk.dll' -or
            $name -like 'SDL3*.dll' -or
            $name -like 'System.*.dll' -or
            $name -like 'Microsoft.*.dll' -or
            $name -ieq 'dxcompiler.dll' -or
            $name -ieq 'dxil.dll' -or
            $name -like 'spirv-cross*.dll' -or
            $sf.Extension -ieq '.pdb' -or
            $sf.Extension -ieq '.exe') {
            throw "Forbidden host/debug binary found in export staging: '$($sf.FullName)'."
        }
    }

    Assert-NoLooseTextures -DirectoryPath $stageDir -ContextLabel "staged export ($Game)"

    # Double-verify with BringPacker --verify-no-loose-textures
    if (-not $bringPackerBuilt) {
        & dotnet build $bringPackerProj -c Release --nologo -v minimal
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to build BringPacker for loose-texture verification (exit code $LASTEXITCODE)."
        }
    }
    & dotnet run --project $bringPackerProj -c Release --no-build -- --verify-no-loose-textures $stageDir
    if ($LASTEXITCODE -ne 0) {
        throw "BringPacker --verify-no-loose-textures failed on staged export for '$Game'."
    }

    # 6. Create deterministic zip and .sha256 file
    $resolvedOutDir = if ([System.IO.Path]::IsPathRooted($OutDir)) {
        $OutDir
    }
    else {
        Join-Path $repoRoot ($OutDir.Replace('/', [System.IO.Path]::DirectorySeparatorChar))
    }
    if (-not (Test-Path -LiteralPath $resolvedOutDir)) {
        New-Item -ItemType Directory -Force -Path $resolvedOutDir | Out-Null
    }

    $zipName = "$Game-v$gameVersion.zip"
    $shaName = "$Game-v$gameVersion.sha256"
    $zipPath = Join-Path $resolvedOutDir $zipName
    $shaPath = Join-Path $resolvedOutDir $shaName

    New-DeterministicZip -SourceDir $stageDir -ZipPath $zipPath

    $sha256 = Get-Sha256Hex -FilePath $zipPath
    $sizeBytes = [int64](Get-Item -LiteralPath $zipPath).Length
    Write-Utf8NoBomAtomic -Path $shaPath -Content ($sha256 + "`n")

    if (-not (Test-Path -LiteralPath $zipPath -PathType Leaf) -or
        $sizeBytes -le 0 -or
        -not (Test-Path -LiteralPath $shaPath -PathType Leaf) -or
        $sha256 -notmatch '^[0-9a-f]{64}$') {
        throw "Export artifact verification failed under '$resolvedOutDir'; skipping pruning of older versions."
    }

    Remove-StaleGameArtifacts `
        -OutDirPath $resolvedOutDir `
        -GameSlug $Game `
        -KeepZipName $zipName `
        -KeepShaName $shaName
}
finally {
    if (Test-Path -LiteralPath $stageDir) {
        Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# 7. Copy catalog thumbnail if present
$thumbnailCandidates = New-Object System.Collections.Generic.List[string]
if (-not [string]::IsNullOrWhiteSpace($gameThumbnailField) -and -not [System.IO.Path]::IsPathRooted($gameThumbnailField)) {
    $thumbnailCandidates.Add((Join-Path $gameDir ($gameThumbnailField.Replace('/', [System.IO.Path]::DirectorySeparatorChar))))
}
$thumbnailCandidates.Add((Join-Path $gameDir 'thumbnail.png'))
$thumbnailCandidates.Add((Join-PathSegments $gameDir @('raw_assets', 'meta', 'thumbnail.png')))

$sourceThumbnail = $null
foreach ($cand in $thumbnailCandidates) {
    if (Test-Path -LiteralPath $cand -PathType Leaf) {
        $sourceThumbnail = $cand
        break
    }
}

$thumbnailUrl = ''
$destThumbnailPath = Join-PathSegments $repoRoot @('catalog', 'thumbnails', "$Game.png")
if ($null -ne $sourceThumbnail) {
    $thumbDir = Split-Path -Parent $destThumbnailPath
    if (-not (Test-Path -LiteralPath $thumbDir)) {
        New-Item -ItemType Directory -Force -Path $thumbDir | Out-Null
    }
    Copy-Item -LiteralPath $sourceThumbnail -Destination $destThumbnailPath -Force
    $thumbnailUrl = "https://$RepoOwner.github.io/$RepoName/thumbnails/$Game.png"
    Write-Host "[export_game] Copied thumbnail -> catalog/thumbnails/$Game.png"
}
else {
    Write-Warning "No thumbnail found for '$Game' (checked game.json thumbnail, thumbnail.png, raw_assets/meta/thumbnail.png)."
}

# 8. Update catalog/manifest.json unless -SkipManifestUpdate
$publishedAt = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
$downloadUrl = "https://github.com/$RepoOwner/$RepoName/releases/download/game-$Game-v$gameVersion/$zipName"

if (-not $SkipManifestUpdate) {
    $manifestPath = Join-PathSegments $repoRoot @('catalog', 'manifest.json')
    $hubObj = [ordered]@{
        version         = '0.1.0'
        sha256          = ''
        sizeBytes       = [int64]0
        downloadUrl     = "https://github.com/$RepoOwner/$RepoName/releases/download/hub-v0.1.0/sensor-hub-v0.1.0-win-x64.zip"
        releaseNotesUrl = "https://github.com/$RepoOwner/$RepoName/releases/tag/hub-v0.1.0"
        publishedAt     = ''
    }
    $existingGames = @{}
    $schemaVersion = 1

    if (Test-Path -LiteralPath $manifestPath) {
        $existingRaw = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8
        if (-not [string]::IsNullOrWhiteSpace($existingRaw)) {
            $existing = $existingRaw | ConvertFrom-Json
            if ($null -ne $existing.PSObject.Properties['schemaVersion'] -and $null -ne $existing.schemaVersion) {
                $schemaVersion = [int]$existing.schemaVersion
            }
            if ($null -ne $existing.PSObject.Properties['hub'] -and $null -ne $existing.hub) {
                $existingHubVer = Get-OptionalStringProperty -Obj $existing.hub -Name 'version'
                if ([string]::IsNullOrWhiteSpace($existingHubVer)) {
                    $existingHubVer = Get-OptionalStringProperty -Obj $existing.hub -Name 'latestVersion' -Default '0.1.0'
                }
                $hubObj = [ordered]@{
                    version         = $existingHubVer
                    sha256          = Get-OptionalStringProperty -Obj $existing.hub -Name 'sha256'
                    sizeBytes       = Get-OptionalInt64Property -Obj $existing.hub -Name 'sizeBytes'
                    downloadUrl     = Get-OptionalStringProperty -Obj $existing.hub -Name 'downloadUrl'
                    releaseNotesUrl = Get-OptionalStringProperty -Obj $existing.hub -Name 'releaseNotesUrl'
                    publishedAt     = Get-OptionalStringProperty -Obj $existing.hub -Name 'publishedAt'
                }
            }
            if ($null -ne $existing.PSObject.Properties['games'] -and $null -ne $existing.games) {
                foreach ($g in @($existing.games)) {
                    $gid = Get-OptionalStringProperty -Obj $g -Name 'id'
                    if (-not [string]::IsNullOrWhiteSpace($gid)) {
                        $existingGames[$gid] = ConvertTo-OrderedGameEntry -SourceObj $g
                    }
                }
            }
        }
    }

    $newEntry = [ordered]@{
        id               = $gameId
        name             = $gameName
        version          = $gameVersion
        description      = $gameDescription
        minHubVersion    = $minHubVersion
        author           = $gameAuthor
        tags             = $gameTags
        entryType        = $entryType
        entryDll         = $entryDll
        expectedDllBytes = $expectedDllBytes
        bundleFiles      = $bundleFiles
        sha256           = $sha256
        sizeBytes        = $sizeBytes
        downloadUrl      = $downloadUrl
        thumbnailUrl     = $thumbnailUrl
        publishedAt      = $publishedAt
    }
    $existingGames[$gameId] = $newEntry

    $sortedGameList = New-Object System.Collections.Generic.List[object]
    foreach ($gid in @($existingGames.Keys | Sort-Object -CaseSensitive)) {
        $sortedGameList.Add($existingGames[$gid])
    }

    $manifestDoc = [ordered]@{
        schemaVersion = $schemaVersion
        generatedAt   = $publishedAt
        hub           = $hubObj
        games         = $sortedGameList
    }

    $jsonText = (ConvertTo-CanonicalJson -Value $manifestDoc) + "`n"
    Write-Utf8NoBomAtomic -Path $manifestPath -Content $jsonText
    Write-Host "[export_game] Updated catalog/manifest.json ($($sortedGameList.Count) game(s))."
}

Write-Host "[export_game] Done!"
Write-Host "  Archive     : $zipPath ($sizeBytes bytes)"
Write-Host "  SHA-256     : $sha256"
Write-Host "  Entry DLL   : $entryDll ($expectedDllBytes bytes)"
Write-Host "  Bundles     : $($bundleFiles.Count) ($(if ($bundleFiles.Count -gt 0) { $bundleFiles -join ', ' } else { 'none' }))"
Write-Host "  Download URL: $downloadUrl"
