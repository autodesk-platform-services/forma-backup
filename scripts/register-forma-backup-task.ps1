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

$resolvedBackupDirectory = [IO.Path]::GetFullPath($BackupDirectory)
$workingDirectory = if (-not [string]::IsNullOrWhiteSpace($ExecutablePath)) {
    Split-Path -Parent $ExecutablePath
} else {
    Split-Path -Parent (Split-Path -Parent $resolvedRunnerPath)
}

function Test-PersistentEnvironmentVariable {
    param([string]$Name)

    $userValue = [Environment]::GetEnvironmentVariable($Name, 'User')
    $machineValue = [Environment]::GetEnvironmentVariable($Name, 'Machine')
    return -not (
        [string]::IsNullOrWhiteSpace($userValue) -and
        [string]::IsNullOrWhiteSpace($machineValue)
    )
}

if (-not (Test-Path -LiteralPath (Join-Path $workingDirectory '.env.local') -PathType Leaf)) {
    $hasClientId = (Test-PersistentEnvironmentVariable 'FORMA_BACKUP_CLIENT_ID') -or
        (Test-PersistentEnvironmentVariable 'APS_CLIENT_ID')
    $hasClientSecret = (Test-PersistentEnvironmentVariable 'FORMA_BACKUP_CLIENT_SECRET') -or
        (Test-PersistentEnvironmentVariable 'APS_CLIENT_SECRET')
    $hasAccountId = (Test-PersistentEnvironmentVariable 'FORMA_BACKUP_ACCOUNT_ID') -or
        (Test-PersistentEnvironmentVariable 'FORMA_BACKUP_HUB_ID') -or
        (Test-PersistentEnvironmentVariable 'FORMA_HUB_ID')
    if (-not $hasClientId -or -not $hasClientSecret -or -not $hasAccountId) {
        throw (
            'Scheduled runs need APS_CLIENT_ID, APS_CLIENT_SECRET, and FORMA_HUB_ID ' +
            '(or FORMA_BACKUP_* overrides) in the task user persistent environment, ' +
            'or a protected .env.local in the task working directory. Do not put secrets in task arguments.'
        )
    }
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
$description = 'Runs Forma Backup daily using protected .env.local or task user environment settings.'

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
