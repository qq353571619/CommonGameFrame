param(
    [string]$UnityPath = $env:UNITY_EDITOR_PATH,
    [ValidateSet("EditMode", "PlayMode")]
    [string]$TestPlatform = "EditMode"
)

$ErrorActionPreference = "Stop"
$projectPath = Join-Path $PSScriptRoot "..\GameClient"
$artifacts = Join-Path $PSScriptRoot "..\artifacts"
New-Item -ItemType Directory -Force -Path $artifacts | Out-Null

if ([string]::IsNullOrWhiteSpace($UnityPath)) {
    $candidates = @(
        "$env:UNITY_HUB\Editor\6000.6.8f1\Editor\Unity.exe",
        "C:\Program Files\Unity\Hub\Editor\6000.6.8f1\Editor\Unity.exe",
        "D:\Program Files\Unity\Hub\Editor\6000.6.8f1\Editor\Unity.exe",
        "D:\Program Files\Unity 6000.6.8f1\Editor\Unity.exe"
    )
    $UnityPath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if ([string]::IsNullOrWhiteSpace($UnityPath) -or -not (Test-Path $UnityPath)) {
    throw "Unity editor not found. Set UNITY_EDITOR_PATH or pass -UnityPath."
}

$runId = "$(Get-Date -Format yyyyMMdd-HHmmssfff)-$PID"
$resultFile = Join-Path $artifacts "$TestPlatform-$runId-results.xml"
if (Test-Path $resultFile) {
    throw "Test result path already exists: $resultFile"
}
$logDirectory = Join-Path $projectPath "Logs\CI"
New-Item -ItemType Directory -Force -Path $logDirectory | Out-Null
$logFile = Join-Path $logDirectory "tests-$TestPlatform-$runId.log"

& $UnityPath -batchmode -nographics -projectPath $projectPath -runTests -testPlatform $TestPlatform -testResults $resultFile -logFile $logFile
if ($LASTEXITCODE -ne 0) {
    throw "Unity $TestPlatform tests failed. See $logFile and result file $resultFile (if created)."
}
if (-not (Test-Path $resultFile)) {
    throw "Unity exited successfully but did not create test results: $resultFile"
}
try {
    $document = [xml](Get-Content -Raw $resultFile)
} catch {
    throw "Unity test results are not valid XML: $resultFile. See $logFile"
}
$root = $document.DocumentElement
if ($null -eq $root -or $root.Name -ne "test-run") {
    throw "Unexpected Unity test result format: $resultFile"
}
$total = 0
$failed = 0
if (-not [int]::TryParse($root.GetAttribute("total"), [ref]$total) -or $total -le 0) {
    throw "Unity reported no executable tests: $resultFile"
}
if (-not [int]::TryParse($root.GetAttribute("failed"), [ref]$failed) -or $failed -ne 0) {
    throw "Unity test results contain failures: $resultFile"
}
Write-Host "Test results: $resultFile ($total tests)"
