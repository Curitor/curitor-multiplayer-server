# Client-against-container check: starts the stack with the diagnostics mode, runs the Unity client test against it, prints the numbers.
#   powershell -File smoke/e2e.ps1 -ProjectPath <Unity project> [-UnityPath <Unity.exe>] [-Entities 300] [-Seconds 10] [-Down] [-SkipUp]
#   Parallel stacks: -ComposeProject <name> -ComposeFile <path> go to every docker compose call and to smoke.ps1; -Containers a,b names the services to wait for.
# Needs: Docker, a Linux server build in ../build (see README), and a Unity project that contains the com.curitor.multiplayer package.
# The stack is started with CURITOR_DIAGNOSTICS=1 (game-neutral ping intent and synthetic moving entities); the session service answers on port 8080.
# Exit code 0 = the test passed. Product id and catalog hash default to the values of server-config.example.json.
param(
    [Parameter(Mandatory)][string]$ProjectPath,
    [string]$UnityPath = '',
    [int]$Entities = 300,
    [int]$Seconds = 10,
    [string]$ProductId = 'my-product',
    [string]$CatalogHash = '0000000000000000',
    [string]$BaseUrl = 'http://127.0.0.1:8080',
    [string]$OutDir = '',
    [string]$ComposeProject = '',
    [string]$ComposeFile = '',
    [string[]]$Containers = @('session-service', 'game-server'),
    [switch]$SkipUp,
    [switch]$Down
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'compose-args.ps1')
$Containers = Split-NameList $Containers
$composeArgs = Get-ComposeArgs $ComposeProject $ComposeFile
$smokeExtra = @('-Containers', ($Containers -join ','))
if ($ComposeProject) { $smokeExtra += @('-ComposeProject', $ComposeProject) }
if ($ComposeFile) { $smokeExtra += @('-ComposeFile', $ComposeFile) }
$serverDir = Split-Path -Parent $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $serverDir 'logs' }
New-Item -ItemType Directory -Force $OutDir | Out-Null

if (-not $UnityPath) {
    $versionFile = Join-Path $ProjectPath 'ProjectSettings\ProjectVersion.txt'
    $ver = ((Get-Content $versionFile | Select-Object -First 1) -replace 'm_EditorVersion:\s*', '').Trim()
    $UnityPath = "C:\Program Files\Unity\Hub\Editor\$ver\Editor\Unity.exe"
}
if (-not (Test-Path $UnityPath)) { Write-Host "FAIL: Unity editor not found at '$UnityPath'. Pass -UnityPath."; exit 1 }

Push-Location $serverDir
try {
    if (-not $SkipUp) {
        $env:CURITOR_DIAGNOSTICS = '1'
        docker compose @composeArgs up -d --build
        if ($LASTEXITCODE -ne 0) { Write-Host 'FAIL: docker compose up failed.'; exit 1 }
    }
    & powershell -NoProfile -File (Join-Path $PSScriptRoot 'smoke.ps1') -BaseUrl $BaseUrl -ProductId $ProductId -CatalogHash $CatalogHash @smokeExtra
    if ($LASTEXITCODE -ne 0) { Write-Host 'FAIL: the stack smoke test failed, not starting Unity.'; exit 1 }

    $env:CURITOR_CONTAINER_E2E = '1'
    $env:CURITOR_E2E_URL = $BaseUrl
    $env:CURITOR_E2E_PRODUCT = $ProductId
    $env:CURITOR_E2E_CATALOG = $CatalogHash
    $env:CURITOR_E2E_ENTITIES = "$Entities"
    $env:CURITOR_E2E_SECONDS = "$Seconds"
    $numbers = Join-Path $OutDir 'e2e-numbers.txt'
    $xml = Join-Path $OutDir 'e2e-results.xml'
    $log = Join-Path $OutDir 'e2e-unity.log'
    foreach ($f in $numbers, $xml) { if (Test-Path $f) { Remove-Item $f } }
    $env:CURITOR_E2E_OUT = $numbers
    $unityArgs = @('-batchmode', '-nographics', '-projectPath', "`"$ProjectPath`"", '-runTests', '-testPlatform', 'PlayMode',
        '-assemblyNames', 'Curitor.Multiplayer.Net.Tests', '-testCategory', 'Container', '-testResults', "`"$xml`"", '-logFile', "`"$log`"")
    $p = Start-Process -FilePath $UnityPath -ArgumentList $unityArgs -PassThru -NoNewWindow
    $p.WaitForExit()
    if (-not (Test-Path $xml)) { Write-Host "FAIL: Unity produced no result file. See $log"; exit 1 }
    [xml]$x = Get-Content -LiteralPath $xml -Raw
    $r = $x.'test-run'
    if (Test-Path $numbers) { Get-Content $numbers }
    $ok = ([int]$r.passed -ge 1) -and ([int]$r.failed -eq 0)
    Write-Host ("{0}: total={1} passed={2} failed={3} skipped={4}" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $r.total, $r.passed, $r.failed, $r.skipped)
    if (-not $ok) { Write-Host "A skipped test means the stack did not answer or CURITOR_CONTAINER_E2E was lost. Details: $log"; exit 1 }
    exit 0
}
finally {
    if ($Down) { docker compose @composeArgs down }
    Pop-Location
}
