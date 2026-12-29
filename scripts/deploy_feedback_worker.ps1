<#
.SYNOPSIS
    Interactive deployment helper for the Sensor Wall Hub Feedback Cloudflare Worker (Cloudflare `cf` 1.0 CLI).

.DESCRIPTION
    Uses the Cloudflare `cf` 1.0 CLI (`cloudflare.config.ts`) to:
    1. Verify Cloudflare authentication (`cf auth whoami --json`, offering `cf auth login` if needed).
    2. Ensure the D1 database exists and update its `id` in `cloudflare.config.ts`.
    3. Apply remote D1 SQL migrations (`cf d1 migrations apply <uuid> --dir ./migrations`).
    4. Deploy the Worker (`cf deploy`) directly on the interactive TTY so first-time
       `workers.dev` subdomain registration prompts work cleanly without PowerShell 5.1 stderr errors.
    5. Securely prompt (`Read-Host -AsSecureString`) for `FEEDBACK_TO_EMAIL` and `RESEND_API_KEY`
       and upload them via `cf workers secrets update --text:file <temp>` (never echoed, never in
       process command-line args, never committed to git).
    6. Run a live `GET /health` smoke check.

.EXAMPLE
    .\scripts\deploy_feedback_worker.ps1

.EXAMPLE
    .\scripts\deploy_feedback_worker.ps1 -SkipSecrets -WorkerUrl "https://sensor-games-feedback.example.workers.dev"
#>

[CmdletBinding()]
param(
    [string]$WorkerDir = "",
    [string]$WorkerName = "sensor-games-feedback",
    [string]$DatabaseName = "sensor-games-feedback-db",
    [string]$WorkerUrl = "",
    [switch]$SkipSecrets,
    [switch]$SkipSmokeTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$PlaceholderUuid = "00000000-0000-0000-0000-000000000000"

if ([string]::IsNullOrWhiteSpace($WorkerDir)) {
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $WorkerDir = Join-Path $repoRoot "services\feedback-worker"
}

if (-not (Test-Path -Path $WorkerDir -PathType Container)) {
    throw "Feedback worker directory not found: $WorkerDir"
}

$configPath = Join-Path $WorkerDir "cloudflare.config.ts"
if (-not (Test-Path -Path $configPath -PathType Leaf)) {
    throw "cloudflare.config.ts not found at: $configPath"
}

function Write-Step {
    param([string]$Message)
    Write-Host ""
    Write-Host "==> $Message" -ForegroundColor Cyan
}

function Assert-CommandAvailable {
    param([string]$CommandName)
    $cmd = Get-Command $CommandName -ErrorAction SilentlyContinue
    if (-not $cmd) {
        throw "Required command '$CommandName' was not found on PATH. Install Node.js 22.19+ and retry."
    }
    return $cmd.Source
}

function Format-WindowsArgument {
    param([string]$Arg)
    if ($null -eq $Arg) {
        return '""'
    }
    if ($Arg.Length -eq 0) {
        return '""'
    }
    if ($Arg -notmatch '[\s"]') {
        return $Arg
    }
    $escaped = [System.Text.RegularExpressions.Regex]::Replace($Arg, '(\\*)"', '$1$1\"')
    $escaped = [System.Text.RegularExpressions.Regex]::Replace($escaped, '(\\*)$', '$1$1')
    return '"' + $escaped + '"'
}

function Invoke-NativeInteractive {
    <#
    .SYNOPSIS
        Runs a native executable directly attached to the console TTY (inheriting stdin/stdout/stderr
        with zero redirection or piping), avoiding Windows PowerShell 5.1 NativeCommandError crashes
        on stderr warnings while preserving interactive prompts (OAuth login, D1 confirmation,
        workers.dev subdomain setup) and returning strictly the integer exit code.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [string]$WorkingDirectory = (Get-Location).Path
    )

    $effectiveFile = $FilePath
    $effectiveArgs = $Arguments
    if ($FilePath -match '\.(cmd|bat)$') {
        $effectiveFile = $env:ComSpec
        if ([string]::IsNullOrWhiteSpace($effectiveFile)) {
            $effectiveFile = "cmd.exe"
        }
        $effectiveArgs = @("/d", "/c", $FilePath) + $Arguments
    }

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $effectiveFile
    $psi.WorkingDirectory = $WorkingDirectory
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $false
    $psi.RedirectStandardOutput = $false
    $psi.RedirectStandardError = $false
    $psi.CreateNoWindow = $false
    $psi.Arguments = (($effectiveArgs | ForEach-Object { Format-WindowsArgument $_ }) -join " ")

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    try {
        if (-not $proc.Start()) {
            throw "Failed to start process: $FilePath"
        }
        $proc.WaitForExit()
        return [int]$proc.ExitCode
    } finally {
        $proc.Dispose()
    }
}

function Invoke-NativeCapture {
    <#
    .SYNOPSIS
        Runs a native executable via System.Diagnostics.Process and captures stdout and stderr
        separately without triggering Windows PowerShell 5.1 NativeCommandError on stderr output.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [string]$WorkingDirectory = (Get-Location).Path
    )

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.WorkingDirectory = $WorkingDirectory
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $psi.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [System.Text.Encoding]::UTF8
    $psi.Arguments = (($Arguments | ForEach-Object { Format-WindowsArgument $_ }) -join " ")

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    try {
        if (-not $proc.Start()) {
            throw "Failed to start process: $FilePath"
        }
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        $stdout = $stdoutTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
        return [PSCustomObject]@{
            ExitCode = $proc.ExitCode
            StdOut   = $stdout
            StdErr   = $stderr
        }
    } finally {
        $proc.Dispose()
    }
}

function Invoke-CfInteractive {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)
    $fullArgs = @($script:CfBin) + $Arguments
    return Invoke-NativeInteractive -FilePath $script:NodeExe -Arguments $fullArgs -WorkingDirectory $WorkerDir
}

function Invoke-CfCapture {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)
    $fullArgs = @($script:CfBin) + $Arguments
    return Invoke-NativeCapture -FilePath $script:NodeExe -Arguments $fullArgs -WorkingDirectory $WorkerDir
}

function Get-CfAuthStatus {
    $res = Invoke-CfCapture -Arguments @("auth", "whoami", "--json")
    if ($res.ExitCode -ne 0 -or [string]::IsNullOrWhiteSpace($res.StdOut)) {
        return $null
    }
    try {
        return ($res.StdOut | ConvertFrom-Json)
    } catch {
        return $null
    }
}

function Get-D1DatabaseIdByName {
    param([string]$Name)
    $res = Invoke-CfCapture -Arguments @("d1", "list", "--name", $Name)
    if ($res.ExitCode -ne 0 -or [string]::IsNullOrWhiteSpace($res.StdOut)) {
        return $null
    }
    try {
        $parsed = $res.StdOut | ConvertFrom-Json
        $items = @($parsed)
        if ($parsed -is [PSCustomObject] -and $parsed.PSObject.Properties["result"]) {
            $items = @($parsed.result)
        }
        foreach ($db in $items) {
            if ($null -ne $db -and $db.name -eq $Name -and -not [string]::IsNullOrWhiteSpace([string]$db.uuid)) {
                return [string]$db.uuid
            }
        }
    } catch {
        return $null
    }
    return $null
}

function Update-D1IdInConfig {
    param(
        [Parameter(Mandatory = $true)][string]$ConfigFilePath,
        [Parameter(Mandatory = $true)][string]$DatabaseId
    )

    $content = [System.IO.File]::ReadAllText($ConfigFilePath, [System.Text.Encoding]::UTF8)
    $d1Pattern = '(bindings\.d1\(\s*\{[\s\S]*?\bid\s*:\s*")([0-9a-fA-F-]{36})(")'
    if ($content -match $d1Pattern) {
        $existingId = $Matches[2]
        if ($existingId -eq $DatabaseId) {
            return $false
        }
        $updated = [System.Text.RegularExpressions.Regex]::Replace(
            $content,
            $d1Pattern,
            ('${1}' + $DatabaseId + '${3}'),
            1
        )
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText($ConfigFilePath, $updated, $utf8NoBom)
        return $true
    }

    throw "Could not locate bindings.d1({ id: `"<uuid>`" }) inside $ConfigFilePath. Update it manually to $DatabaseId."
}

function Set-CfSecretSecure {
    param(
        [Parameter(Mandatory = $true)][string]$SecretName,
        [Parameter(Mandatory = $true)][string]$PromptText,
        [switch]$RequireEmailFormat
    )

    $secureValue = Read-Host -Prompt $PromptText -AsSecureString
    $bstr = [System.IntPtr]::Zero
    $plain = $null
    $tempFile = $null
    try {
        $bstr = [System.Runtime.InteropServices.Marshal]::SecureStringToBSTR($secureValue)
        $plain = [System.Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
        if ($null -ne $plain) {
            $plain = $plain.Trim()
        }

        if ([string]::IsNullOrEmpty($plain)) {
            Write-Host "Skipped updating $SecretName (keeping existing secret, if configured)." -ForegroundColor Yellow
            return
        }

        if ($RequireEmailFormat) {
            if (($plain.IndexOf("@") -le 0) -or ($plain.IndexOf("@") -ge ($plain.Length - 1)) -or ($plain -match "\s")) {
                throw "$SecretName does not look like a valid email address. Aborting without modifying secret."
            }
        }

        # Pass secret via a short-lived temp file (`--text:file`) so the value never
        # appears in process command-line arguments, terminal output, or repo files.
        $tempFile = Join-Path ([System.IO.Path]::GetTempPath()) ("cf-secret-" + [System.Guid]::NewGuid().ToString("N") + ".tmp")
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText($tempFile, $plain, $utf8NoBom)

        Write-Host "Uploading Cloudflare Worker secret '$SecretName'..." -ForegroundColor Gray
        $res = Invoke-CfCapture -Arguments @(
            "workers", "secrets", "update", $SecretName,
            "--worker", $WorkerName,
            "--type", "secret_text",
            "--text:file", $tempFile
        )
        if ($res.ExitCode -ne 0) {
            $errDetail = ""
            if (-not [string]::IsNullOrWhiteSpace($res.StdErr)) {
                $errDetail = " Details: " + $res.StdErr.Trim()
            }
            throw "Failed to set Cloudflare Worker secret '$SecretName' (exit code $($res.ExitCode)).$errDetail"
        }
        Write-Host "Updated secret '$SecretName'." -ForegroundColor Green
    } finally {
        if ($null -ne $tempFile -and (Test-Path -Path $tempFile -PathType Leaf)) {
            try {
                [System.IO.File]::WriteAllBytes($tempFile, (New-Object byte[] 64))
            } catch {
                # Best-effort zeroing before delete.
            }
            Remove-Item -Path $tempFile -Force -ErrorAction SilentlyContinue
        }
        if ($bstr -ne [System.IntPtr]::Zero) {
            [System.Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
        }
        $plain = $null
        if ($null -ne $secureValue) {
            $secureValue.Dispose()
        }
    }
}

function Resolve-NormalizedWorkerUrl {
    param(
        [string]$RawInput,
        [string]$DefaultWorkerName
    )

    if ([string]::IsNullOrWhiteSpace($RawInput)) {
        return $null
    }

    $value = $RawInput.Trim()
    if ($value -match '^https?://') {
        $value = $value.TrimEnd("/")
        $value = [System.Text.RegularExpressions.Regex]::Replace($value, '(/v1/feedback|/health)$', '', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
        return $value.TrimEnd("/")
    }

    $value = $value.TrimEnd("/")
    if ($value -notmatch '\.') {
        # User entered just their account workers.dev subdomain (e.g. "my-org").
        return "https://$DefaultWorkerName.$value.workers.dev"
    }
    if ($value -match '^[a-zA-Z0-9-]+\.workers\.dev$') {
        # User entered "<subdomain>.workers.dev" without the worker prefix.
        return "https://$DefaultWorkerName.$value"
    }
    return "https://$value"
}

$script:NodeExe = Assert-CommandAvailable -CommandName "node"
$npmCmd = Get-Command "npm.cmd" -ErrorAction SilentlyContinue
if ($npmCmd) {
    $npmExe = $npmCmd.Source
} else {
    $npmExe = Assert-CommandAvailable -CommandName "npm"
}
$script:CfBin = Join-Path $WorkerDir "node_modules\cf\bin\cf"

Push-Location $WorkerDir
try {
    if (-not (Test-Path -Path $script:CfBin -PathType Leaf)) {
        Write-Step "Installing npm dependencies in $WorkerDir"
        $npmExit = Invoke-NativeInteractive -FilePath $npmExe -Arguments @("install") -WorkingDirectory $WorkerDir
        if ($npmExit -ne 0) {
            throw "npm install failed with exit code $npmExit."
        }
        if (-not (Test-Path -Path $script:CfBin -PathType Leaf)) {
            throw "Cloudflare CLI ('cf') was not installed at $script:CfBin."
        }
    }

    Write-Step "Checking Cloudflare authentication (cf auth whoami)"
    $auth = Get-CfAuthStatus
    if ($null -eq $auth -or $auth.authenticated -ne $true) {
        Write-Host "Not currently logged into Cloudflare via 'cf'." -ForegroundColor Yellow
        $choice = Read-Host "Run 'npx cf auth login' now? [Y/n]"
        if ([string]::IsNullOrWhiteSpace($choice) -or $choice.Trim().ToLowerInvariant() -eq "y") {
            $loginExit = Invoke-CfInteractive -Arguments @("auth", "login")
            if ($loginExit -ne 0) {
                throw "cf auth login failed with exit code $loginExit."
            }
            $auth = Get-CfAuthStatus
            if ($null -eq $auth -or $auth.authenticated -ne $true) {
                throw "Cloudflare authentication is still not active after 'cf auth login'."
            }
        } else {
            throw "Cloudflare login is required before deploying. Run 'npx cf auth login' (or set CLOUDFLARE_API_TOKEN) and retry."
        }
    }

    $accountCount = 0
    if ($auth.PSObject.Properties["accounts"] -and $null -ne $auth.accounts) {
        $accountCount = @($auth.accounts).Count
    }
    Write-Host "Authenticated to Cloudflare (source: $($auth.authSource), accounts: $accountCount)." -ForegroundColor Green

    Write-Step "Ensuring D1 database '$DatabaseName' exists"
    $resolvedDbId = Get-D1DatabaseIdByName -Name $DatabaseName
    if ([string]::IsNullOrWhiteSpace($resolvedDbId)) {
        Write-Host "Creating D1 database '$DatabaseName'..." -ForegroundColor Gray
        $createRes = Invoke-CfCapture -Arguments @("d1", "create", "--name", $DatabaseName)
        if ($createRes.ExitCode -ne 0) {
            if (-not [string]::IsNullOrWhiteSpace($createRes.StdErr)) {
                Write-Host $createRes.StdErr.Trim() -ForegroundColor Yellow
            }
            throw "Failed to create D1 database '$DatabaseName' (exit code $($createRes.ExitCode))."
        }
        try {
            $createdObj = $createRes.StdOut | ConvertFrom-Json
            if ($null -ne $createdObj -and $createdObj.PSObject.Properties["uuid"]) {
                $resolvedDbId = [string]$createdObj.uuid
            }
        } catch {
            # Fallback to listing below.
        }
        if ([string]::IsNullOrWhiteSpace($resolvedDbId)) {
            $resolvedDbId = Get-D1DatabaseIdByName -Name $DatabaseName
        }
        if (-not [string]::IsNullOrWhiteSpace($resolvedDbId)) {
            Write-Host "Created D1 database '$DatabaseName' ($resolvedDbId)." -ForegroundColor Green
        }
    } else {
        Write-Host "Found existing D1 database '$DatabaseName' ($resolvedDbId)." -ForegroundColor Green
    }

    if ([string]::IsNullOrWhiteSpace($resolvedDbId) -or $resolvedDbId -eq $PlaceholderUuid) {
        throw "Could not determine valid D1 database UUID for '$DatabaseName'. Run 'npx cf d1 list' and update cloudflare.config.ts."
    }

    if (Update-D1IdInConfig -ConfigFilePath $configPath -DatabaseId $resolvedDbId) {
        Write-Host "Updated FEEDBACK_DB id in cloudflare.config.ts to $resolvedDbId." -ForegroundColor Green
    }

    Write-Step "Applying remote D1 migrations (cf d1 migrations apply $resolvedDbId)"
    $migExit = Invoke-CfInteractive -Arguments @("d1", "migrations", "apply", $resolvedDbId, "--dir", "./migrations")
    if ($migExit -ne 0) {
        throw "Failed to apply D1 migrations (exit code $migExit)."
    }

    Write-Step "Deploying Feedback Worker (cf deploy)"
    Write-Host "Note: If this is your first Worker on this account, 'cf deploy' will interactively prompt you to register a free *.workers.dev subdomain." -ForegroundColor Gray
    $deployExit = Invoke-CfInteractive -Arguments @("deploy")
    if ($deployExit -ne 0) {
        Write-Host ""
        Write-Host "If deployment stopped because a workers.dev subdomain is not yet registered:" -ForegroundColor Yellow
        Write-Host "  1. Run this script in an interactive PowerShell terminal and answer the subdomain prompt, OR" -ForegroundColor Yellow
        Write-Host "  2. Open https://dash.cloudflare.com -> Workers & Pages -> Overview -> Set your workers.dev subdomain, then re-run this script." -ForegroundColor Yellow
        throw "cf deploy failed with exit code $deployExit."
    }

    if (-not $SkipSecrets) {
        Write-Step "Configuring Cloudflare Worker secrets (never stored in git or cloudflare.config.ts)"
        Write-Host "Leave a prompt blank and press Enter to keep an already-configured secret." -ForegroundColor Gray

        Set-CfSecretSecure `
            -SecretName "FEEDBACK_TO_EMAIL" `
            -PromptText "Enter FEEDBACK_TO_EMAIL (private recipient inbox, e.g. feedback-owner@example.com)" `
            -RequireEmailFormat

        Set-CfSecretSecure `
            -SecretName "RESEND_API_KEY" `
            -PromptText "Enter RESEND_API_KEY (starts with re_)"

        Set-CfSecretSecure `
            -SecretName "IP_HASH_SALT" `
            -PromptText "Optional: Enter IP_HASH_SALT (random string for hashing client IPs; Enter to skip)"
    } else {
        Write-Step "Skipping secret prompts (-SkipSecrets specified)"
    }

    $resolvedWorkerUrl = Resolve-NormalizedWorkerUrl -RawInput $WorkerUrl -DefaultWorkerName $WorkerName
    if ([string]::IsNullOrWhiteSpace($resolvedWorkerUrl)) {
        $workerInfoRes = Invoke-CfCapture -Arguments @("workers", "get", $WorkerName)
        if ($workerInfoRes.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($workerInfoRes.StdOut)) {
            if ($workerInfoRes.StdOut -match 'https://[a-zA-Z0-9._-]+\.workers\.dev') {
                $resolvedWorkerUrl = $Matches[0].TrimEnd("/")
            }
        }
    }

    if (-not $SkipSmokeTest) {
        Write-Step "Running GET /health smoke check"
        if ([string]::IsNullOrWhiteSpace($resolvedWorkerUrl)) {
            $entered = Read-Host "Enter the deployed Worker URL shown above (e.g. https://$WorkerName.<subdomain>.workers.dev, or just <subdomain>; Enter to skip)"
            $resolvedWorkerUrl = Resolve-NormalizedWorkerUrl -RawInput $entered -DefaultWorkerName $WorkerName
        }

        if (-not [string]::IsNullOrWhiteSpace($resolvedWorkerUrl)) {
            $healthUrl = "$resolvedWorkerUrl/health"
            $health = Invoke-RestMethod -Uri $healthUrl -Method Get -TimeoutSec 20
            if (($health.ok -ne $true) -or ($health.service -ne "sensor-games-feedback")) {
                throw "Unexpected /health response from $healthUrl : $($health | ConvertTo-Json -Compress)"
            }
            Write-Host "Health check PASSED: $healthUrl -> $($health | ConvertTo-Json -Compress)" -ForegroundColor Green
        } else {
            Write-Host "Skipped /health smoke check (no Worker URL provided)." -ForegroundColor Yellow
        }
    }

    Write-Host ""
    Write-Host "Deployment complete!" -ForegroundColor Green
    if (-not [string]::IsNullOrWhiteSpace($resolvedWorkerUrl)) {
        Write-Host "Configure Sensor Wall Hub Feedback Endpoint URL to:" -ForegroundColor Cyan
        Write-Host "  $resolvedWorkerUrl/v1/feedback" -ForegroundColor White
    } else {
        Write-Host "Configure Sensor Wall Hub Feedback Endpoint URL to:" -ForegroundColor Cyan
        Write-Host "  https://$WorkerName.<your-subdomain>.workers.dev/v1/feedback" -ForegroundColor White
    }
    Write-Host "Secrets FEEDBACK_TO_EMAIL and RESEND_API_KEY remain encrypted inside Cloudflare Worker Secrets." -ForegroundColor Gray
} finally {
    Pop-Location
}
