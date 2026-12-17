param(
    [string]$Configuration = "Release",
    [string]$Output = ".\artifacts\agent",
    [int]$HeartbeatSeconds = 0,
    [string]$ServerBaseUrl = "http://127.0.0.1:5000",
    [string]$LogPath,
    [string]$LogLevel,
    [string]$RuntimeIdentifier,
    [string]$Version = "1.2.6",
    [switch]$SelfContained
)

$ErrorActionPreference = "Stop"
$commonScript = Join-Path $PSScriptRoot "Common.ps1"
. $commonScript

if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Agent version must use major.minor.patch, for example 1.2.6."
}

$project = Join-Path $PSScriptRoot "..\src\LanAgent\LanAgent.csproj"
$outputPath = Get-OutputPath -RelativePath $Output

if ($RuntimeIdentifier) {
    dotnet restore $project -r $RuntimeIdentifier
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet restore failed for LanAgent"
    }
}

$publishArguments = @(
    "publish",
    $project,
    "-c", $Configuration,
    "-o", $outputPath,
    "-p:Version=$Version"
)

if ($RuntimeIdentifier) {
    $publishArguments += @("-r", $RuntimeIdentifier)
}

if ($SelfContained) {
    $publishArguments += @("--self-contained", "true")
}

dotnet @publishArguments
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed for LanAgent"
}

$appSettingsPath = Join-Path $outputPath "appsettings.json"
Update-JsonFile -Path $appSettingsPath -Mutator {
    param($json)

    if ($HeartbeatSeconds -gt 0) {
        $json.Agent.HeartbeatSeconds = $HeartbeatSeconds
    }

    if ($ServerBaseUrl) {
        $json.Bootstrap.ServerBaseUrl = $ServerBaseUrl
    }

    if ($LogPath) {
        $json.FileLogging.Path = $LogPath
    }

    if ($LogLevel) {
        $json.FileLogging.MinimumLevel = $LogLevel
    }
}

Write-Host "Published LanAgent to $outputPath"
