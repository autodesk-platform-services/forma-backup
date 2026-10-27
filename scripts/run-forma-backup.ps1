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

# The application alone parses .env.local as data and validates APS/legacy
# environment aliases. Never dot-source a settings file or place secrets in args.
Assert-NoCredentialArguments -Arguments $ExtraArgs

# Do not create destination directories before settings validation or when the
# caller selected --enumerate-only.
$resolvedBackupDirectory = [IO.Path]::GetFullPath($BackupDirectory)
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
