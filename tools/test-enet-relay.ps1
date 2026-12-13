# =========================================================================
#  End-to-end test of the UDP/ENet transport (PPSSPP 2.0, AdhocUseUdp=Yes).
#
#  Starts a throwaway server on spare ports, then plays PPSSPP over ENet:
#  control login, relay PDP, relay PTP (listen/connect/accept) and a mixed
#  TCP+UDP pair in the same relay table.
#
#  usage: powershell -ExecutionPolicy Bypass -File tools\test-enet-relay.ps1
# =========================================================================
param(
    [int]$AdhocPort = 27612,
    [int]$RelayPort = 27613,
    [int]$PublicPort = 44801,
    [int]$AdminPort = 44802
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$bin = Join-Path $root 'bin'
$exe = Join-Path $bin 'AdHocServer.exe'
$probe = Join-Path $bin 'EnetE2E.exe'
$script:failures = 0

function Assert([bool]$condition, [string]$name, [string]$detail) {
    if ($condition) { Write-Host ("  [ok]   " + $name) -ForegroundColor Green }
    else { Write-Host ("  [FAIL] " + $name + "  " + $detail) -ForegroundColor Red; $script:failures++ }
}

if (-not (Test-Path $exe)) { Write-Host "missing $exe - run build.cmd" -ForegroundColor Red; exit 1 }

# --- compile the ENet probe (never touches bin\AdHocServer.exe) -----------
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { Write-Host 'csc.exe not found' -ForegroundColor Red; exit 1 }

$enetSources = Get-ChildItem (Join-Path $root 'src\AdHocServer\Net\Enet') -Filter *.cs |
    ForEach-Object { '"' + $_.FullName + '"' }
$probeSource = '"' + (Join-Path $root 'src\EnetE2E\EnetE2E.cs') + '"'
$rsp = Join-Path $env:TEMP ('enet-e2e-' + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.rsp')
@($probeSource) + $enetSources | Set-Content -Path $rsp -Encoding ASCII

Write-Host '  [..]   compiling the ENet probe' -ForegroundColor DarkGray
& $csc /nologo /target:exe /langversion:4 /warn:4 /out:"$probe" /reference:System.dll /reference:System.Core.dll "@$rsp" 2>&1 |
    ForEach-Object { Write-Host ("    " + $_) -ForegroundColor DarkGray }
Remove-Item $rsp -Force -ErrorAction SilentlyContinue
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $probe)) {
    Write-Host 'EnetE2E did not compile' -ForegroundColor Red
    exit 1
}

# --- ports must be free ---------------------------------------------------
foreach ($port in @($AdhocPort, $RelayPort, $PublicPort, $AdminPort)) {
    $busy = Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue
    if ($busy) {
        Write-Host ("tcp port " + $port + " is already in use (pid " + $busy[0].OwningProcess + "), pick other ports") -ForegroundColor Red
        exit 1
    }
}
foreach ($port in @($AdhocPort, $RelayPort)) {
    $busyUdp = Get-NetUDPEndpoint -LocalPort $port -ErrorAction SilentlyContinue
    if ($busyUdp) {
        Write-Host ("udp port " + $port + " is already in use (pid " + $busyUdp[0].OwningProcess + "), pick other ports") -ForegroundColor Red
        exit 1
    }
}

# --- throwaway server -----------------------------------------------------
$sandbox = Join-Path $env:TEMP ('adhoc-enet-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $sandbox | Out-Null
Copy-Item (Join-Path $bin '*') $sandbox -Recurse -Force
Remove-Item (Join-Path $sandbox 'config.ini') -ErrorAction SilentlyContinue
Remove-Item (Join-Path $sandbox 'logs\*.log') -ErrorAction SilentlyContinue
Remove-Item (Join-Path $sandbox 'data\chat.json') -ErrorAction SilentlyContinue

$ini = @"
[server]
adhocPort=$AdhocPort
adhocPortFallbacks=
udpEnabled=true
[web]
publicPort=$PublicPort
publicPortFallbacks=
adminPort=$AdminPort
adminPortFallbacks=
[relay]
enabled=true
port=$RelayPort
udpEnabled=true
[logging]
level=Debug
"@
Set-Content -Path (Join-Path $sandbox 'config.ini') -Value $ini -Encoding ASCII

$stdout = Join-Path $sandbox 'stdout.log'
$stderr = Join-Path $sandbox 'stderr.log'
$server = $null
try {
    $server = Start-Process -FilePath (Join-Path $sandbox 'AdHocServer.exe') `
        -ArgumentList '--headless', '--level', 'Debug' `
        -WorkingDirectory $sandbox -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr

    $health = $null
    $deadline = (Get-Date).AddSeconds(20)
    while ((Get-Date) -lt $deadline) {
        try {
            $health = Invoke-WebRequest -UseBasicParsing ("http://127.0.0.1:" + $PublicPort + "/api/health") -TimeoutSec 2
            if ($health.StatusCode -eq 200) { break }
        } catch { }
        Start-Sleep -Milliseconds 200
    }
    Assert ($null -ne $health -and $health.StatusCode -eq 200) 'throwaway server is up' ''

    $serverLog = ''
    if (Test-Path $stdout) { $serverLog += (Get-Content $stdout -Raw) }
    $logFiles = @(Get-ChildItem (Join-Path $sandbox 'logs') -Filter 'adhoc-*.log' -ErrorAction SilentlyContinue)
    foreach ($lf in $logFiles) { $serverLog += (Get-Content $lf.FullName -Raw) }

    Assert ($serverLog -match 'UDP/ENet listening') 'relay/control report a UDP/ENet listener' ''
    Assert ($serverLog -match ('UDP/ENet listening[^\r\n]*:' + $RelayPort)) 'relay ENet bound its port' ''
    Assert ($serverLog -match ('UDP/ENet listening[^\r\n]*:' + $AdhocPort)) 'control ENet bound its port' ''

    Write-Host ''
    & $probe $AdhocPort $RelayPort 2>&1 | ForEach-Object { Write-Host $_ }
    $probeExit = $LASTEXITCODE
    Assert ($probeExit -eq 0) 'ENet end-to-end probe passed' ('exit ' + $probeExit)

    # the TCP path must still work next to the UDP one
    $tcp = New-Object System.Net.Sockets.TcpClient
    try {
        $tcp.Connect('127.0.0.1', $RelayPort)
        Assert ($tcp.Connected) 'relay still accepts TCP while ENet is on' ''
    } catch {
        Assert $false 'relay still accepts TCP while ENet is on' $_.Exception.Message
    } finally {
        if ($tcp) { $tcp.Close() }
    }
}
finally {
    if ($server -and -not $server.HasExited) {
        try { $server.Kill() } catch { }
        try { $server.WaitForExit(5000) | Out-Null } catch { }
    }
    Start-Sleep -Milliseconds 300
    if (Test-Path $sandbox) { Remove-Item $sandbox -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host ''
if ($script:failures -eq 0) {
    Write-Host 'All ENet relay checks passed.' -ForegroundColor Green
    exit 0
}
Write-Host ($script:failures.ToString() + ' check(s) failed.') -ForegroundColor Red
exit 1
