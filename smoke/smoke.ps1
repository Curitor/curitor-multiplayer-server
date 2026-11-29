# Smoke test of the running server stack (docker compose up). Works with Windows PowerShell 5.1 and PowerShell 7.
#   powershell -File smoke/smoke.ps1 [-BaseUrl http://127.0.0.1:8080] [-RelayHost <host>] [-RelayPort <port>]
#                                    [-ProductId my-product] [-CatalogHash 0000000000000000] [-SkipContainers]
#                                    [-Containers a,b] [-ComposeProject name] [-ComposeFile path] [-HealthTimeoutSeconds 120]
# -ComposeProject/-ComposeFile go to every docker compose call (-p/-f). -ResolveOnly prints the resolved arguments and exits.
# The relay is reached where the lobby answer says (like a client does), so a stack on other ports is tested without extra arguments;
# -RelayHost/-RelayPort override it (for example when the announced host is a LAN name this machine cannot resolve).
# Needs the stack running with the values of server-config.json (product id and catalog hash). Exit code 0 = all steps passed.
param(
    [string]$BaseUrl = 'http://127.0.0.1:8080',
    [string]$RelayHost = '',
    [int]$RelayPort = 0,
    [string]$ProductId = 'my-product',
    [string]$CatalogHash = '0000000000000000',
    [int]$ProtocolVersion = 1,
    [string[]]$Containers = @('session-service', 'game-server'),
    [string]$ComposeProject = '',
    [string]$ComposeFile = '',
    [int]$HealthTimeoutSeconds = 120,
    [switch]$SkipContainers,
    [switch]$ResolveOnly
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'compose-args.ps1')
$Containers = Split-NameList $Containers
$composeArgs = Get-ComposeArgs $ComposeProject $ComposeFile
if ($ResolveOnly) {
    Write-Host ('containers=' + ($Containers -join '|'))
    Write-Host ('compose=' + ($composeArgs -join ' '))
    exit 0
}
$failed = 0
function Step([string]$name, [bool]$ok, [string]$detail) {
    if (-not $ok) { $script:failed++ }
    Write-Host ('{0,-5} {1}: {2}' -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $name, $detail)
}

# Same FNV-1a over UTF-16 code units as ProductIds.Hash in the module.
function Get-ProductHash([string]$text) {
    [long]$h = 2166136261
    foreach ($c in $text.ToCharArray()) {
        $v = [int]$c
        $h = (($h -bxor ($v -band 255)) * 16777619) -band 4294967295L
        $h = (($h -bxor ($v -shr 8)) * 16777619) -band 4294967295L
    }
    return [uint32]$h
}

# Returns @{ Status; Body } and never throws on an HTTP error status.
function Call([string]$method, [string]$path, $body) {
    $req = [System.Net.HttpWebRequest]::Create($BaseUrl + $path)
    $req.Method = $method
    $req.Timeout = 5000
    if ($null -ne $body) {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($body | ConvertTo-Json -Depth 6 -Compress))
        $req.ContentType = 'application/json'
        $req.ContentLength = $bytes.Length
        $s = $req.GetRequestStream(); $s.Write($bytes, 0, $bytes.Length); $s.Close()
    }
    try { $resp = $req.GetResponse() } catch [System.Net.WebException] { $resp = $_.Exception.Response; if ($null -eq $resp) { throw } }
    $text = (New-Object IO.StreamReader($resp.GetResponseStream())).ReadToEnd()
    $status = [int]$resp.StatusCode
    $resp.Close()
    $json = $null
    if ($text) { try { $json = $text | ConvertFrom-Json } catch { } }
    return @{ Status = $status; Body = $json }
}

function Receive-Udp([System.Net.Sockets.UdpClient]$client, [int]$timeoutMs) {
    $client.Client.ReceiveTimeout = $timeoutMs
    $ep = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
    try { return $client.Receive([ref]$ep) } catch [System.Net.Sockets.SocketException] { return $null }
}

# 1 Containers healthy (HEALTHCHECK: session service /health, game server heartbeat file).
if (-not $SkipContainers) {
    foreach ($name in $Containers) {
        $state = ''
        $detail = ''
        $deadline = (Get-Date).AddSeconds($HealthTimeoutSeconds)
        while ((Get-Date) -lt $deadline) {
            $ErrorActionPreference = 'Continue'
            $id = (& docker compose @composeArgs ps -q $name 2>&1 | Out-String).Trim()
            $psCode = $LASTEXITCODE
            $ErrorActionPreference = 'Stop'
            if ($psCode -ne 0) { $detail = "docker compose ps failed for '$name': $id (check the service name, -ComposeProject and -ComposeFile)"; break }
            if ($id) {
                $ErrorActionPreference = 'Continue'
                $state = (& docker inspect --format '{{.State.Health.Status}}' ($id -split '\s+')[0] 2>&1 | Out-String).Trim()
                $ErrorActionPreference = 'Stop'
            }
            if ($state -eq 'healthy') { break }
            Start-Sleep -Seconds 3
        }
        if (-not $detail) { $detail = "health status '$state' (waited at most ${HealthTimeoutSeconds}s)" }
        Step "container $name" ($state -eq 'healthy') $detail
    }
}

# 2 Health endpoint.
$h = Call 'GET' '/health' $null
Step 'GET /health' ($h.Status -eq 200 -and $h.Body.status -eq 'ok') "HTTP $($h.Status), status '$($h.Body.status)', product '$($h.Body.product)'"

# 3 Lobby, join with matching and mismatching handshakes.
$pid32 = Get-ProductHash $ProductId
$good = @{ productId = $pid32; protocolVersion = $ProtocolVersion; catalogHash = $CatalogHash }
$lobby = Call 'POST' '/lobbies' @{ name = 'Smoke'; maxPlayers = 2; isPrivate = $true; handshake = $good }
Step 'create lobby' ($lobby.Status -eq 200 -and $lobby.Body.joinCode) "HTTP $($lobby.Status), join code '$($lobby.Body.joinCode)', relay $($lobby.Body.relay.host):$($lobby.Body.relay.port)"
if ($lobby.Status -ne 200) { Write-Host "RESULT: FAIL ($failed failed steps)"; exit 1 }
$code = $lobby.Body.joinCode
# A stack on other ports (a second product next to the first) announces its own relay; sending to a fixed 7778 would reach the other stack's relay.
if (-not $RelayHost) { $RelayHost = [string]$lobby.Body.relay.host }
if ($RelayPort -le 0) { $RelayPort = [int]$lobby.Body.relay.port }

$bad = @{ productId = $pid32; protocolVersion = $ProtocolVersion; catalogHash = 'deadbeefdeadbeef' }
$rejected = Call 'POST' '/lobbies/join' @{ joinCode = $code; handshake = $bad }
Step 'join with wrong catalog hash is rejected' ($rejected.Status -ge 400 -and $rejected.Body.error.code) "HTTP $($rejected.Status), code '$($rejected.Body.error.code)'"
$otherProduct = @{ productId = [uint32](($pid32 + 1) % 4294967296); protocolVersion = $ProtocolVersion; catalogHash = $CatalogHash }
$rejected2 = Call 'POST' '/lobbies/join' @{ joinCode = $code; handshake = $otherProduct }
Step 'join with wrong product is rejected' ($rejected2.Status -ge 400 -and $rejected2.Body.error.code) "HTTP $($rejected2.Status), code '$($rejected2.Body.error.code)'"
$joined = Call 'POST' '/lobbies/join' @{ joinCode = $code; handshake = $good }
Step 'join with matching handshake is accepted' ($joined.Status -eq 200 -and $joined.Body.slot -eq 1) "HTTP $($joined.Status), slot $($joined.Body.slot)"

# 4 Allocation: only the host may ask; the answer names a game server of the pool.
$denied = Call 'POST' '/allocations' @{ sessionId = $lobby.Body.sessionId; relayToken = $joined.Body.relayToken }
Step 'allocation by a non-host is refused' ($denied.Status -eq 403) "HTTP $($denied.Status)"
$alloc = Call 'POST' '/allocations' @{ sessionId = $lobby.Body.sessionId; relayToken = $lobby.Body.relayToken }
Step 'allocation returns a game server' ($alloc.Status -eq 200 -and $alloc.Body.host -and $alloc.Body.port) "HTTP $($alloc.Status), $($alloc.Body.host):$($alloc.Body.port)"

# 5 Relay: both members bind with their token, the client sends to the host, the host answers to the client.
function Bind-Packet([string]$tokenHex) {
    $b = New-Object byte[] 18
    $b[0] = 1; $b[1] = 0
    for ($i = 0; $i -lt 16; $i++) { $b[2 + $i] = [Convert]::ToByte($tokenHex.Substring($i * 2, 2), 16) }
    return , $b
}
$hostUdp = New-Object System.Net.Sockets.UdpClient(0)
$clientUdp = New-Object System.Net.Sockets.UdpClient(0)
try {
    $relayIp = $null
    if (-not [System.Net.IPAddress]::TryParse($RelayHost, [ref]$relayIp)) { $relayIp = [System.Net.Dns]::GetHostAddresses($RelayHost) | Where-Object { $_.AddressFamily -eq 'InterNetwork' } | Select-Object -First 1 }
    $relay = New-Object System.Net.IPEndPoint($relayIp, $RelayPort)
    $ackOk = $true
    foreach ($m in @(@($hostUdp, $lobby.Body.relayToken), @($clientUdp, $joined.Body.relayToken))) {
        $bind = Bind-Packet $m[1]
        [void]$m[0].Send($bind, $bind.Length, $relay)
        $ack = Receive-Udp $m[0] 2000
        if ($null -eq $ack -or $ack[0] -ne 3) { $ackOk = $false }
    }
    Step 'relay bind acknowledged for both members' $ackOk 'kind 3 received'

    $data = [byte[]](2, 0, 11, 22, 33)
    [void]$clientUdp.Send($data, $data.Length, $relay)
    $atHost = Receive-Udp $hostUdp 2000
    Step 'relay forwards client -> host' ($null -ne $atHost -and $atHost[1] -eq 1 -and $atHost[2] -eq 11 -and $atHost[4] -eq 33) $(if ($null -eq $atHost) { 'nothing received' } else { 'slot ' + $atHost[1] + ', payload ' + (($atHost[2..($atHost.Length - 1)]) -join ',') })

    $reply = [byte[]](2, 1, 44, 55)
    [void]$hostUdp.Send($reply, $reply.Length, $relay)
    $atClient = Receive-Udp $clientUdp 2000
    Step 'relay forwards host -> client' ($null -ne $atClient -and $atClient[2] -eq 44 -and $atClient[3] -eq 55) $(if ($null -eq $atClient) { 'nothing received' } else { 'payload ' + (($atClient[2..($atClient.Length - 1)]) -join ',') })
}
finally { $hostUdp.Close(); $clientUdp.Close() }

# 6 Metrics reflect the relayed traffic; the host leaving closes the lobby.
$metrics = Call 'GET' '/metrics' $null
Step 'GET /metrics counts relayed traffic' ($metrics.Status -eq 200 -and $metrics.Body.relayBytes -gt 0) "relayBytes $($metrics.Body.relayBytes), lobbies $($metrics.Body.lobbies)"
$left = Call 'POST' "/lobbies/$($lobby.Body.sessionId)/leave" @{ relayToken = $lobby.Body.relayToken }
Step 'host leaves, lobby closes' ($left.Status -eq 204) "HTTP $($left.Status)"

if ($failed -gt 0) { Write-Host "RESULT: FAIL ($failed failed steps)"; exit 1 }
Write-Host 'RESULT: PASS'
exit 0
