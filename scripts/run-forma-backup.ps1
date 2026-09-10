#requires -Version 5.1

[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$BackupDirectory,

    [ValidateRange(1, [int]::MaxValue)]
    [int]$BackupsToRotate = 1,

    [string]$ExecutablePath = $env:FORMA_BACKUP_EXECUTABLE,

    [AllowEmptyCollection()]
    [string[]]$ExtraArgs = @()
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-RequiredEnvironment {
    $credentialNames = @(
        'FORMA_BACKUP_CLIENT_ID',
        'FORMA_BACKUP_CLIENT_SECRET'
    )

    $missingNames = @(
        foreach ($name in $credentialNames) {
            $value = [Environment]::GetEnvironmentVariable($name, 'Process')
            if ([string]::IsNullOrWhiteSpace($value)) {
                $name
            }
        }
    )

    if ($missingNames.Count -gt 0) {
        throw (
            "Missing required environment variable(s): {0}. " +
            "Set them in the environment of the user running Forma Backup. " +
            "Credentials are deliberately not accepted as script parameters."
        ) -f ($missingNames -join ', ')
    }

    $accountId = [Environment]::GetEnvironmentVariable('FORMA_BACKUP_ACCOUNT_ID', 'Process')
    $hubId = [Environment]::GetEnvironmentVariable('FORMA_BACKUP_HUB_ID', 'Process')
    if ([string]::IsNullOrWhiteSpace($accountId) -and [string]::IsNullOrWhiteSpace($hubId)) {
        throw (
            'Set either FORMA_BACKUP_ACCOUNT_ID or FORMA_BACKUP_HUB_ID. ' +
            'Forma Backup derives the missing identifier from the one provided.'
        )
    }
}

function Assert-NoCredentialArguments {
    param([string[]]$Arguments)

    foreach ($argument in $Arguments) {
        if ($argument -match '^(?i)--?(clientid|clientsecret|accountid|hubid|smtppassword)(=|$)') {
            $optionName = ($argument -split '=', 2)[0]
            throw (
                "Sensitive option '$optionName' is not allowed in ExtraArgs. " +
                'Use environment variables instead.'
            )
        }
    }
}

function Resolve-FormaBackupExecutable {
    param([string]$RequestedPath)

    if (-not [string]::IsNullOrWhiteSpace($RequestedPath)) {
        if (Test-Path -LiteralPath $RequestedPath -PathType Leaf) {
            return (Resolve-Path -LiteralPath $RequestedPath).Path
        }

        $requestedCommand = Get-Command $RequestedPath -CommandType Application -ErrorAction SilentlyContinue
        if ($null -ne $requestedCommand) {
            return $requestedCommand.Source
        }

        throw "FormaBackup executable not found at '$RequestedPath'."
    }

    $applicationRoot = Split-Path -Parent $PSScriptRoot
    $candidatePaths = @(
        (Join-Path $applicationRoot 'publish/FormaBackup.exe'),
        (Join-Path $applicationRoot 'publish/FormaBackup'),
        (Join-Path $applicationRoot 'FormaBackup.exe'),
        (Join-Path $applicationRoot 'FormaBackup')
    )

    foreach ($candidatePath in $candidatePaths) {
        if (Test-Path -LiteralPath $candidatePath -PathType Leaf) {
            return (Resolve-Path -LiteralPath $candidatePath).Path
        }
    }

    $command = Get-Command 'FormaBackup' -CommandType Application -ErrorAction SilentlyContinue
    if ($null -ne $command) {
        return $command.Source
    }

    throw (
        'Could not find the FormaBackup executable. Publish the application first, ' +
        'provide -ExecutablePath, or set FORMA_BACKUP_EXECUTABLE.'
    )
}

Assert-RequiredEnvironment
Assert-NoCredentialArguments -Arguments $ExtraArgs

if (-not (Test-Path -LiteralPath $BackupDirectory)) {
    New-Item -ItemType Directory -Path $BackupDirectory -Force | Out-Null
}

if (-not (Test-Path -LiteralPath $BackupDirectory -PathType Container)) {
    throw "Backup directory '$BackupDirectory' is not a directory."
}

$resolvedBackupDirectory = (Resolve-Path -LiteralPath $BackupDirectory).Path
$resolvedExecutable = Resolve-FormaBackupExecutable -RequestedPath $ExecutablePath
$applicationArguments = @(
    '--backupdirectory', $resolvedBackupDirectory,
    '--backupstorotate', $BackupsToRotate.ToString([Globalization.CultureInfo]::InvariantCulture)
) + $ExtraArgs

Write-Host "Starting Forma Backup into '$resolvedBackupDirectory' (rotation: $BackupsToRotate)."
& $resolvedExecutable @applicationArguments
$formaBackupExitCode = $LASTEXITCODE

if ($formaBackupExitCode -ne 0) {
    Write-Error "FormaBackup exited with code $formaBackupExitCode." -ErrorAction Continue
}

exit $formaBackupExitCode
