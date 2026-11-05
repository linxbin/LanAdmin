param(
    [string]$Configuration = "Release",
    [int]$HeartbeatSeconds = 30,
    [string]$ServerBaseUrl = "http://127.0.0.1:5000",
    [string]$Version = "1.2.2",
    [string]$RuntimeIdentifier = "win-x64",
    [string]$SetupWorkerRuntimeIdentifier = "win-x64"
)

$ErrorActionPreference = "Stop"
$commonScript = Join-Path $PSScriptRoot "Common.ps1"
. $commonScript

$iscc = Get-InnoSetupCompiler

$publishAgentScript = Join-Path $PSScriptRoot "publish-agent.ps1"
& $publishAgentScript `
    -Configuration $Configuration `
    -HeartbeatSeconds $HeartbeatSeconds `
    -ServerBaseUrl $ServerBaseUrl `
    -Version $Version `
    -RuntimeIdentifier $RuntimeIdentifier `
    -SelfContained

$publishSetupWorkerScript = Join-Path $PSScriptRoot "publish-setup-worker.ps1"
& $publishSetupWorkerScript `
    -Configuration $Configuration `
    -RuntimeIdentifier $SetupWorkerRuntimeIdentifier

$issPath = Join-Path (Get-ProjectRoot) "installer\inno\LanAgent.iss"
& $iscc "/DMyAppVersion=$Version" $issPath
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup compilation failed for LanAgent.iss"
}
