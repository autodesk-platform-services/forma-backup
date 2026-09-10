#requires -Version 5.1
#requires -Modules ScheduledTasks

[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [Parameter(Mandatory = $true)]
    [ValidateNotNullOrEmpty()]
    [string]$BackupDirectory,

    [ValidateRange(1, [int]::MaxValue)]
    [int]$BackupsToRotate = 1,

    [datetime]$DailyAt = [datetime]::Today.AddHours(2),

    [ValidateNotNullOrEmpty()]
    [string]$TaskName = 'Forma Backup',

    [string]$RunnerPath = (Join-Path $PSScriptRoot 'run-forma-backup.ps1'),

    [string]$ExecutablePath,

    [string[]]$ExtraArgs = @(),

    [switch]$RunOnlyWhenLoggedOn,

    [switch]$RunNow,

    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:OS -ne 'Windows_NT') {
    throw 'Windows Task Scheduler registration is only supported on Windows.'
}

function ConvertTo-PowerShellLiteral {
    param([AllowEmptyString()][string]$Value)
    return "'" + $Value.Replace("'", "''") + "'"
}

foreach ($argument in $ExtraArgs) {
    if ($argument -match '^(?i)--?(clientid|clientsecret|accountid|hubid|smtppassword)(=|$)') {
        $optionName = ($argument -split '=', 2)[0]
        throw (
            "Sensitive option '$optionName' is not allowed in ExtraArgs. " +
            'Use environment variables instead.'
        )
    }
}

if (-not (Test-Path -LiteralPath $RunnerPath -PathType Leaf)) {
    throw "Forma Backup runner not found at '$RunnerPath'."
}
$resolvedRunnerPath = (Resolve-Path -LiteralPath $RunnerPath).Path

if (-not [string]::IsNullOrWhiteSpace($ExecutablePath)) {
    if (-not (Test-Path -LiteralPath $ExecutablePath -PathType Leaf)) {
        throw "FormaBackup executable not found at '$ExecutablePath'."
    }
    $ExecutablePath = (Resolve-Path -LiteralPath $ExecutablePath).Path
}

if (-not (Test-Path -LiteralPath $BackupDirectory)) {
    New-Item -ItemType Directory -Path $BackupDirectory -Force | Out-Null
}
if (-not (Test-Path -LiteralPath $BackupDirectory -PathType Container)) {
    throw "Backup path '$BackupDirectory' is not a directory."
}
$resolvedBackupDirectory = (Resolve-Path -LiteralPath $BackupDirectory).Path

function Test-PersistentEnvironmentVariable {
    param([string]$Name)

    $userValue = [Environment]::GetEnvironmentVariable($Name, 'User')
    $machineValue = [Environment]::GetEnvironmentVariable($Name, 'Machine')
    return -not (
        [string]::IsNullOrWhiteSpace($userValue) -and
        [string]::IsNullOrWhiteSpace($machineValue)
    )
}

$credentialNames = @(
    'FORMA_BACKUP_CLIENT_ID',
    'FORMA_BACKUP_CLIENT_SECRET'
)
$missingPersistentNames = @(
    foreach ($name in $credentialNames) {
        if (-not (Test-PersistentEnvironmentVariable $name)) {
            $name
        }
    }
)

if ($missingPersistentNames.Count -gt 0) {
    throw (
        "Scheduled runs require these variables in the task user's persistent User or Machine environment: {0}. " +
        "Set them through Windows environment-variable settings before registering the task. " +
        "Do not put secrets in the task arguments."
    ) -f ($missingPersistentNames -join ', ')
}

$hasPersistentAccountId = Test-PersistentEnvironmentVariable 'FORMA_BACKUP_ACCOUNT_ID'
$hasPersistentHubId = Test-PersistentEnvironmentVariable 'FORMA_BACKUP_HUB_ID'
if (-not $hasPersistentAccountId -and -not $hasPersistentHubId) {
    throw (
        'Scheduled runs require either FORMA_BACKUP_ACCOUNT_ID or FORMA_BACKUP_HUB_ID ' +
        'in the task user''s persistent User or Machine environment.'
    )
}

$existingTask = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if ($null -ne $existingTask -and -not $Force) {
    throw "A scheduled task named '$TaskName' already exists. Use -Force to replace it."
}

$runnerLiteral = ConvertTo-PowerShellLiteral $resolvedRunnerPath
$backupLiteral = ConvertTo-PowerShellLiteral $resolvedBackupDirectory
$commandText = "& $runnerLiteral -BackupDirectory $backupLiteral -BackupsToRotate $BackupsToRotate"

if (-not [string]::IsNullOrWhiteSpace($ExecutablePath)) {
    $commandText += ' -ExecutablePath ' + (ConvertTo-PowerShellLiteral $ExecutablePath)
}

if ($ExtraArgs.Count -gt 0) {
    $extraArgumentLiterals = $ExtraArgs | ForEach-Object { ConvertTo-PowerShellLiteral $_ }
    $commandText += ' -ExtraArgs @(' + ($extraArgumentLiterals -join ',') + ')'
}

$commandText += '; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }'
$encodedCommand = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($commandText))
$powerShellCommandName = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh.exe' } else { 'powershell.exe' }
$powerShellCommand = Get-Command $powerShellCommandName -CommandType Application -ErrorAction Stop
$powerShellPath = $powerShellCommand.Source
$workingDirectory = if (-not [string]::IsNullOrWhiteSpace($ExecutablePath)) {
    Split-Path -Parent $ExecutablePath
} else {
    Split-Path -Parent (Split-Path -Parent $resolvedRunnerPath)
}
$actionParameters = @{
    Execute          = $powerShellPath
    Argument         = "-NoLogo -NoProfile -NonInteractive -EncodedCommand $encodedCommand"
    WorkingDirectory = $workingDirectory
}
$action = New-ScheduledTaskAction @actionParameters
$trigger = New-ScheduledTaskTrigger -Daily -At $DailyAt
$settingsParameters = @{
    StartWhenAvailable  = $true
    MultipleInstances  = 'IgnoreNew'
    ExecutionTimeLimit = New-TimeSpan -Hours 24
}
$settings = New-ScheduledTaskSettingsSet @settingsParameters

$userId = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$logonType = if ($RunOnlyWhenLoggedOn) { 'Interactive' } else { 'S4U' }
$principal = New-ScheduledTaskPrincipal -UserId $userId -LogonType $logonType -RunLevel Limited
$description = 'Runs Forma Backup daily using APS credentials from the task user environment.'

if ($PSCmdlet.ShouldProcess($TaskName, 'Register daily Forma Backup scheduled task')) {
    $registrationParameters = @{
        TaskName   = $TaskName
        Action     = $action
        Trigger    = $trigger
        Settings   = $settings
        Principal  = $principal
        Description = $description
    }
    if ($Force) {
        $registrationParameters.Force = $true
    }

    Register-ScheduledTask @registrationParameters | Out-Null
    Write-Host "Registered '$TaskName' to run daily at $($DailyAt.ToString('HH:mm'))."

    if (-not $RunOnlyWhenLoggedOn) {
        Write-Warning 'The default S4U logon can run while signed out, but it cannot use the current user network credentials. Use a local backup directory or -RunOnlyWhenLoggedOn for authenticated network paths.'
    }

    if ($RunNow) {
        Start-ScheduledTask -TaskName $TaskName
        Write-Host "Started '$TaskName'."
    }
}
