<#
.SYNOPSIS
    Runs the PCConnect v1 (MySQL) -> v2 (PostgreSQL) migration tool safely.

.DESCRIPTION
    Supports running directly against reachable MySQL/PostgreSQL instances OR
    opening a temporary local SSH tunnel to the aaPanel VPS so neither MySQL
    (3306) nor PostgreSQL (5432) ever needs to be exposed on a public interface.

    Credentials are read from environment variables (or a local gitignored .env
    file via -EnvFile) so they never appear in command-line arguments or git.

.EXAMPLE
    # 1. Dry-run (reads MySQL, writes nothing to PostgreSQL):
    .\tools\migrate-legacy-db.ps1 -Action dry-run -SshHost "root@130.162.164.140" -SshKeyPath "..\Oracle Server Main\Private Key.key"

    # 2. Full idempotent import + verification gates:
    .\tools\migrate-legacy-db.ps1 -Action import -SshHost "root@130.162.164.140" -SshKeyPath "..\Oracle Server Main\Private Key.key"

    # 3. Inspect any flagged legacy rows:
    .\tools\migrate-legacy-db.ps1 -Action exceptions -SshHost "root@130.162.164.140" -SshKeyPath "..\Oracle Server Main\Private Key.key"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [ValidateSet("dry-run", "import", "status", "verify", "exceptions", "resolve-exceptions")]
    [string]$Action = "dry-run",

    [string]$ResolveReason = "",

    [string]$EnvFile = "",

    [string]$SshHost = "",

    [string]$SshKeyPath = "",

    [int]$LocalMysqlPort = 13306,

    [int]$LocalPostgresPort = 15433,

    [string]$RemotePostgresContainer = "pcconnect-postgres-1"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

if (-not [string]::IsNullOrWhiteSpace($EnvFile)) {
    if (-not (Test-Path $EnvFile)) {
        throw "EnvFile '$EnvFile' was not found."
    }

    foreach ($line in Get-Content $EnvFile) {
        $trimmed = $line.Trim()
        if ($trimmed.Length -eq 0 -or $trimmed.StartsWith("#")) {
            continue
        }

        $eq = $trimmed.IndexOf("=")
        if ($eq -gt 0) {
            $k = $trimmed.Substring(0, $eq).Trim()
            $v = $trimmed.Substring($eq + 1).Trim()
            [Environment]::SetEnvironmentVariable($k, $v, "Process")
        }
    }
}

# Map deploy/.env shorthand names onto PCConnect.LegacyMigrator env vars if set
if ([string]::IsNullOrWhiteSpace($env:PCCONNECT_KEK__CURRENTKEKID) -and -not [string]::IsNullOrWhiteSpace($env:KEK_CURRENT_ID)) {
    $env:PCCONNECT_KEK__CURRENTKEKID = $env:KEK_CURRENT_ID
}
if ([string]::IsNullOrWhiteSpace($env:PCCONNECT_KEK__KEYS__k1) -and -not [string]::IsNullOrWhiteSpace($env:KEK_KEY_K1)) {
    $env:PCCONNECT_KEK__KEYS__k1 = $env:KEK_KEY_K1
}
if ([string]::IsNullOrWhiteSpace($env:PCCONNECT_KEK__KEYS__k2) -and -not [string]::IsNullOrWhiteSpace($env:KEK_KEY_K2)) {
    $env:PCCONNECT_KEK__KEYS__k2 = $env:KEK_KEY_K2
}

$tunnelProcess = $null

try {
    if (-not [string]::IsNullOrWhiteSpace($SshHost)) {
        $sshArgs = @("-o", "StrictHostKeyChecking=accept-new", "-o", "ExitOnForwardFailure=yes")
        if (-not [string]::IsNullOrWhiteSpace($SshKeyPath)) {
            $resolvedKey = (Resolve-Path $SshKeyPath).Path
            $sshArgs += @("-i", $resolvedKey)
        }

        Write-Host "Resolving internal PostgreSQL container IP on $SshHost..." -ForegroundColor Cyan
        $pgIp = (& ssh @sshArgs $SshHost "docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' $RemotePostgresContainer").Trim()
        if ([string]::IsNullOrWhiteSpace($pgIp)) {
            throw "Could not resolve Docker IP for container '$RemotePostgresContainer' on $SshHost. Make sure the v2 Docker stack is running."
        }

        Write-Host "Opening SSH tunnel (localhost:$LocalMysqlPort -> 127.0.0.1:3306, localhost:$LocalPostgresPort -> ${pgIp}:5432)..." -ForegroundColor Cyan
        $forwardArgs = $sshArgs + @(
            "-N",
            "-L", "127.0.0.1:${LocalMysqlPort}:127.0.0.1:3306",
            "-L", "127.0.0.1:${LocalPostgresPort}:${pgIp}:5432",
            $SshHost
        )

        $tunnelProcess = Start-Process -FilePath "ssh" -ArgumentList $forwardArgs -WindowStyle Hidden -PassThru
        Start-Sleep -Seconds 2
        if ($tunnelProcess.HasExited) {
            throw "SSH tunnel exited prematurely with code $($tunnelProcess.ExitCode)."
        }

        if ([string]::IsNullOrWhiteSpace($env:PCCONNECT_DATABASE__CONNECTIONSTRING) -and -not [string]::IsNullOrWhiteSpace($env:POSTGRES_PASSWORD)) {
            $env:PCCONNECT_DATABASE__CONNECTIONSTRING = "Host=127.0.0.1;Port=$LocalPostgresPort;Database=pcconnect;Username=pcconnect;Password=$($env:POSTGRES_PASSWORD)"
        }
    }

    if ([string]::IsNullOrWhiteSpace($env:PCCONNECT_DATABASE__CONNECTIONSTRING)) {
        throw "Set PCCONNECT_DATABASE__CONNECTIONSTRING (or POSTGRES_PASSWORD with -SshHost / -EnvFile)."
    }

    Push-Location $repoRoot
    try {
        Write-Host "Building PCConnect.LegacyMigrator..." -ForegroundColor Cyan
        & dotnet build "src\PCConnect.LegacyMigrator\PCConnect.LegacyMigrator.csproj" -c Release --nologo -v quiet
        if ($LASTEXITCODE -ne 0) {
            throw "Build of PCConnect.LegacyMigrator failed."
        }

        $cliArgs = @("run", "--project", "src\PCConnect.LegacyMigrator\PCConnect.LegacyMigrator.csproj", "-c", "Release", "--no-build", "--", $Action)
        if ($Action -eq "resolve-exceptions" -and -not [string]::IsNullOrWhiteSpace($ResolveReason)) {
            $cliArgs += $ResolveReason
        }

        Write-Host "Executing pcconnect-import $Action..." -ForegroundColor Cyan
        & dotnet @cliArgs
        exit $LASTEXITCODE
    }
    finally {
        Pop-Location
    }
}
finally {
    if ($null -ne $tunnelProcess -and -not $tunnelProcess.HasExited) {
        Write-Host "Closing temporary SSH tunnel..." -ForegroundColor DarkGray
        Stop-Process -Id $tunnelProcess.Id -Force -ErrorAction SilentlyContinue
    }
}
