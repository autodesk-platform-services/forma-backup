#requires -Version 5.1

[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()]
    [string]$Configuration = 'Release',

    [string]$Runtime,

    [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'publish'),

    [switch]$SelfContained,

    [switch]$NoRestore
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($SelfContained -and [string]::IsNullOrWhiteSpace($Runtime)) {
    throw '-SelfContained requires an explicit runtime, for example win-x64, linux-x64, or osx-arm64.'
}

if ($null -eq (Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue)) {
    throw '.NET SDK 9 or later is required to publish Forma Backup. The runtime alone is not sufficient.'
}

$applicationRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $applicationRoot 'FormaBackup/FormaBackup.csproj'
if (-not (Test-Path -LiteralPath $projectPath -PathType Leaf)) {
    throw "Forma Backup project not found at '$projectPath'."
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$resolvedOutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path
$publishArguments = @(
    'publish',
    $projectPath,
    '--configuration', $Configuration,
    '--output', $resolvedOutputDirectory
)

if (-not [string]::IsNullOrWhiteSpace($Runtime)) {
    $publishArguments += @('--runtime', $Runtime)
}

if ($SelfContained) {
    $publishArguments += @('--self-contained', 'true')
} else {
    $publishArguments += @('--self-contained', 'false')
}

if ($NoRestore) {
    $publishArguments += '--no-restore'
}

& dotnet @publishArguments
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

Write-Host "Published Forma Backup to '$resolvedOutputDirectory'."
