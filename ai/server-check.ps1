# Environment check for the agent skill curitor-server-start. Prints ONE JSON object (schema 1) on stdout and changes nothing:
# no network call, no file written, no container touched. One exception to "purely reading": it binds each of the three ports for a moment
# to see whether it is free (a stack that is just starting may miss that moment). Works with Windows PowerShell 5.1 and PowerShell 7 (pwsh on Windows, macOS, Linux).
#   powershell -NoProfile -File ai/server-check.ps1 [-ServerFolder <folder>] [-ProductId <id>] [-HttpPort 8080] [-RelayPort 7778] [-GamePort 7777] [-BaseUrl http://127.0.0.1:8080]
# Ports default to the facts file next to this script (server.json). Answers per question: found/true/false or free/busy; unknown values are null.
param(
    [string]$ServerFolder = '',
    [string]$ProductId = '',
    [int]$HttpPort = 0,
    [int]$RelayPort = 0,
    [int]$GamePort = 0,
    [string]$BaseUrl = ''
)
$ErrorActionPreference = 'Continue'
$facts = $null
$factsPath = Join-Path $PSScriptRoot 'server.json'
if (Test-Path -LiteralPath $factsPath) { $facts = Get-Content -Raw -LiteralPath $factsPath | ConvertFrom-Json }
if (-not $facts) { [Console]::Error.WriteLine("server-check: facts file $factsPath is missing"); exit 2 }
if ($HttpPort -le 0) { $HttpPort = [int]$facts.ports.http.default }
if ($RelayPort -le 0) { $RelayPort = [int]$facts.ports.relay.default }
if ($GamePort -le 0) { $GamePort = [int]$facts.ports.game.default }
if (-not $BaseUrl) { $BaseUrl = "http://127.0.0.1:$HttpPort" }

# Runs a native command and returns its trimmed output, or $null when it is missing or fails.
function Get-Output([string]$exe, [string[]]$arguments) {
    if (-not (Get-Command $exe -ErrorAction SilentlyContinue)) { return $null }
    try {
        $out = & $exe @arguments 2>$null
        if ($LASTEXITCODE -ne 0) { return $null }
        return (($out | Out-String).Trim())
    } catch { return $null }
}
function Test-PortFree([string]$protocol, [int]$port) {
    try {
        if ($protocol -eq 'tcp') {
            $l = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Any, $port)
            $l.Start(); $l.Stop()
        } else {
            $u = New-Object System.Net.Sockets.UdpClient($port)
            $u.Close()
        }
        return 'free'
    } catch { return 'busy' }
}

$platform = 'unknown'
if ($PSVersionTable.PSEdition -ne 'Core' -or $IsWindows) { $platform = 'windows' }
elseif ($IsMacOS) { $platform = 'macos' }
elseif ($IsLinux) { $platform = 'linux' }

$composeVersion = Get-Output 'docker' @('compose', 'version', '--short')
$daemonVersion = Get-Output 'docker' @('info', '--format', '{{.ServerVersion}}')
$sdks = Get-Output 'dotnet' @('--list-sdks')
$sdkList = @()
if ($sdks) { $sdkList = @($sdks -split "`n" | ForEach-Object { ($_ -split '\s+')[0] } | Where-Object { $_ }) }
$major = [int]$facts.requires.dotnet.sdkMajor
$stacks = Get-Output 'docker' @('compose', 'ls', '--format', 'json')
$containers = Get-Output 'docker' @('ps', '--format', '{{.Names}}')
[string[]]$containerList = @()
if ($containers) { $containerList = @($containers -split "`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ }) }
$stackList = @()
if ($stacks) { try { $stackList = @($stacks | ConvertFrom-Json | ForEach-Object { $_.Name }) } catch { $stackList = @() } }

$server = [ordered]@{ folder = $null; found = $false; version = $null; tag = $null; dirty = $null; dirtyFiles = @(); configExists = $null; configProductId = $null; productMatches = $null; override = $null }
if ($ServerFolder) {
    $server.folder = $ServerFolder
    $marker = Join-Path $ServerFolder $facts.server.markerFolder
    $versionFile = Join-Path $ServerFolder $facts.server.versionFile
    $server.found = [bool]((Test-Path -LiteralPath $marker) -and (Test-Path -LiteralPath $versionFile))
    if ($server.found) {
        $server.version = (Get-Content -Raw -LiteralPath $versionFile).Trim()
        if (Test-Path -LiteralPath (Join-Path $ServerFolder '.git')) {
            $server.tag = Get-Output 'git' @('-C', $ServerFolder, 'describe', '--tags', '--exact-match')
            $porcelain = Get-Output 'git' @('-C', $ServerFolder, 'status', '--porcelain')
            if ($null -ne $porcelain) {
                $server.dirty = ($porcelain.Length -gt 0)
                $server.dirtyFiles = @($porcelain -split "`n" | ForEach-Object { $_.TrimEnd() } | Where-Object { $_ } | ForEach-Object { $_ -replace '^\s*\S+\s+', '' })
            }
        }
        $cfg = Join-Path $ServerFolder $facts.server.configFile
        $server.configExists = [bool](Test-Path -LiteralPath $cfg)
        if ($server.configExists) {
            try {
                $c = Get-Content -Raw -LiteralPath $cfg | ConvertFrom-Json
                $server.configProductId = [string]$c.($facts.server.configProductKey)
                if ($ProductId) { $server.productMatches = ($server.configProductId -ieq $ProductId) }
            } catch { $server.configProductId = $null }
        }
        $server.override = [bool](Test-Path -LiteralPath (Join-Path $ServerFolder $facts.server.composeOverride))
    }
}

$health = [ordered]@{ url = ($BaseUrl.TrimEnd('/') + $facts.health.path); status = $null }
try {
    $req = [System.Net.WebRequest]::Create($health.url); $req.Timeout = 2000
    $resp = $req.GetResponse(); $health.status = [int]$resp.StatusCode; $resp.Close()
} catch [System.Net.WebException] {
    if ($_.Exception.Response) { $health.status = [int]$_.Exception.Response.StatusCode }
} catch { }

$block = $null
if ($ProductId) { $block = @($facts.productPorts.entries | Where-Object { $_.productId -ieq $ProductId })[0] }

$result = [ordered]@{
    schema      = 1
    platform    = $platform
    powershell  = $PSVersionTable.PSVersion.ToString()
    docker      = [ordered]@{ cli = [bool](Get-Command docker -ErrorAction SilentlyContinue); daemon = [bool]$daemonVersion; engineVersion = $daemonVersion; compose = $composeVersion }
    dotnet      = [ordered]@{ sdks = [string[]]$sdkList; hasRequiredSdk = [bool]@($sdkList | Where-Object { $_ -like "$major.*" }).Count }
    ports       = [ordered]@{
        http  = [ordered]@{ port = $HttpPort; protocol = 'tcp'; state = (Test-PortFree 'tcp' $HttpPort) }
        relay = [ordered]@{ port = $RelayPort; protocol = 'udp'; state = (Test-PortFree 'udp' $RelayPort) }
        game  = [ordered]@{ port = $GamePort; protocol = 'udp'; state = (Test-PortFree 'udp' $GamePort) }
    }
    knownBlock  = if ($block) { [ordered]@{ productId = $block.productId; http = $block.http; relay = $block.relay; game = $block.game; provenAgainstServer = $block.provenAgainstServer } } else { $null }
    composeStacks = $stackList
    containers  = $containerList
    server      = $server
    health      = $health
}
$result | ConvertTo-Json -Depth 6
exit 0
