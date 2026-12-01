param(
    [string]$UnityPath = $env:UNITY_EDITOR_PATH,
    [ValidateSet("StandaloneWindows64", "StandaloneOSX", "StandaloneLinux64", "Android", "iOS", "WebGL")]
    [string]$Target = "StandaloneWindows64",
    [switch]$Development,
    [ValidateSet("Mono", "Il2Cpp")]
    [string]$DesktopDevelopmentBackend = "Mono"
)

$ErrorActionPreference = "Stop"
$projectPath = Join-Path $PSScriptRoot "..\GameClient"
$logs = Join-Path $projectPath "Logs\CI"
New-Item -ItemType Directory -Force -Path $logs | Out-Null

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

$method = switch ($Target) {
    "StandaloneWindows64" {
        if ($Development) {
            if ($DesktopDevelopmentBackend -eq "Il2Cpp") { "Frame.Editor.BuildRunner.BuildWindowsIl2CppDevelopment" }
            else { "Frame.Editor.BuildRunner.BuildWindowsMonoDevelopment" }
        } else { "Frame.Editor.BuildRunner.BuildWindowsRelease" }
    }
    "StandaloneOSX" { if ($Development) { "Frame.Editor.BuildRunner.BuildMacDevelopment" } else { "Frame.Editor.BuildRunner.BuildMacRelease" } }
    "StandaloneLinux64" { if ($Development) { "Frame.Editor.BuildRunner.BuildLinuxDevelopment" } else { "Frame.Editor.BuildRunner.BuildLinuxRelease" } }
    "Android" { if ($Development) { "Frame.Editor.BuildRunner.BuildAndroidDevelopment" } else { "Frame.Editor.BuildRunner.BuildAndroidRelease" } }
    "iOS" { if ($Development) { "Frame.Editor.BuildRunner.BuildIosDevelopment" } else { "Frame.Editor.BuildRunner.BuildIosRelease" } }
    "WebGL" { if ($Development) { "Frame.Editor.BuildRunner.BuildWebGlDevelopment" } else { "Frame.Editor.BuildRunner.BuildWebGlRelease" } }
}

$runId = "$(Get-Date -Format yyyyMMdd-HHmmssfff)-$PID-$DesktopDevelopmentBackend"
$logFile = Join-Path $logs "build-$Target-$runId.log"
& $UnityPath -batchmode -nographics -projectPath $projectPath -executeMethod $method -quit -logFile $logFile
if ($LASTEXITCODE -ne 0) {
    throw "Unity build failed. See $logFile"
}
Write-Host "Build log: $logFile"
