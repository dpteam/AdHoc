# =========================================================================
#  Loopback self test for the C# ENet stack (src\AdHocServer\Net\Enet).
#
#  Compiles the ENet sources together with src\EnetTest\EnetTest.cs into
#  bin\EnetTest.exe and runs it. The test drives both ends of a connection
#  inside one process on 127.0.0.1 with an OS assigned port, so it does not
#  touch the running AdHocServer, its ports (27312/27313/44501/44502) or
#  bin\AdHocServer.exe.
#
#  usage: powershell -ExecutionPolicy Bypass -File tools\test-enet.ps1 [-Verbose]
# =========================================================================
param(
    [switch]$Verbose
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$bin = Join-Path $root 'bin'
$srcEnet = Join-Path $root 'src\AdHocServer\Net\Enet'
$testSource = Join-Path $root 'src\EnetTest\EnetTest.cs'
$exe = Join-Path $bin 'EnetTest.exe'

# ports the real server owns - the test must never touch them
$reservedPorts = @(27312, 27313, 44501, 44502)

$script:failures = 0

function Assert([bool]$condition, [string]$name, [string]$detail) {
    if ($condition) { Write-Host ("  [ok]   " + $name) -ForegroundColor Green }
    else { Write-Host ("  [FAIL] " + $name + "  " + $detail) -ForegroundColor Red; $script:failures++ }
}

function Find-Csc {
    $candidates = @(
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'),
        (Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe')
    )
    foreach ($path in $candidates) {
        if (Test-Path $path) { return $path }
    }
    return $null
}

Write-Host ""
Write-Host "DPT.PSP ENet loopback test" -ForegroundColor Cyan
Write-Host ""

# ---- preflight ----------------------------------------------------------
$csc = Find-Csc
Assert ($null -ne $csc) 'csc.exe from .NET Framework 4.x is available' 'install .NET Framework 4.0 or newer'
if ($null -eq $csc) { exit 1 }

Assert (Test-Path $srcEnet) 'ENet sources exist' $srcEnet
Assert (Test-Path $testSource) 'test source exists' $testSource
if (-not (Test-Path $srcEnet) -or -not (Test-Path $testSource)) { exit 1 }

# the real server must keep running; make sure we are not stealing its ports
foreach ($port in $reservedPorts) {
    $busy = Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue
    if ($busy) {
        Write-Host ("  [info] port " + $port + " is in use (pid " + $busy[0].OwningProcess + ") - that is the live server, leaving it alone") -ForegroundColor DarkGray
    }
}

if (-not (Test-Path $bin)) { New-Item -ItemType Directory -Path $bin | Out-Null }

# ---- compile ------------------------------------------------------------
$sources = @(Get-ChildItem (Join-Path $srcEnet '*.cs') | Sort-Object Name | ForEach-Object { $_.FullName })
$sources += $testSource

Assert ($sources.Count -ge 5) 'ENet sources were collected' ("found " + $sources.Count + " files")

Write-Host ("  [..] compiling " + $sources.Count + " file(s) with " + (Split-Path -Leaf $csc)) -ForegroundColor DarkGray

$compileLog = & $csc /nologo /target:exe /platform:anycpu /langversion:4 /warn:4 /optimize+ `
    /out:"$exe" /reference:System.dll /reference:System.Core.dll $sources 2>&1
$compileCode = $LASTEXITCODE

if ($compileCode -ne 0 -or $compileLog) {
    Write-Host "  --- compiler output ---" -ForegroundColor Yellow
    if ($compileLog) { $compileLog | ForEach-Object { Write-Host ("  " + $_) -ForegroundColor Yellow } }
}

Assert ($compileCode -eq 0) 'ENet sources compile with /langversion:4 and no errors' ("exit " + $compileCode)
Assert (Test-Path $exe) 'bin\EnetTest.exe was produced' $exe
if ($compileCode -ne 0 -or -not (Test-Path $exe)) {
    Write-Host ""
    Write-Host "$($script:failures) check(s) failed." -ForegroundColor Red
    exit 1
}

# ---- run ----------------------------------------------------------------
Write-Host ""
$arguments = @()
if ($Verbose) { $arguments += '-v' }

$output = & $exe @arguments 2>&1
$runCode = $LASTEXITCODE

$output | ForEach-Object {
    $line = [string]$_
    if ($line -match '\[ok\]') { Write-Host $line -ForegroundColor Green }
    elseif ($line -match '\[FAIL\]') { Write-Host $line -ForegroundColor Red }
    elseif ($line -match '^\s*$') { Write-Host $line }
    else { Write-Host $line -ForegroundColor Gray }
}

$okCount = ($output | Where-Object { [string]$_ -match '\[ok\]' }).Count
$failCount = ($output | Where-Object { [string]$_ -match '\[FAIL\]' }).Count

Write-Host ""
Assert ($runCode -eq 0) 'EnetTest.exe exits with code 0' ("exit " + $runCode)
Assert ($okCount -ge 40) 'the suite ran a meaningful number of checks' ("ok=" + $okCount)
Assert ($failCount -eq 0) 'no check failed inside the suite' ("failed=" + $failCount)
Assert (($output | Where-Object { [string]$_ -match 'All ENet checks passed' }).Count -eq 1) 'suite reported success' ''

# the reserved ports must still belong to whoever had them
foreach ($port in $reservedPorts) {
    $busy = Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue
    if ($busy) { Write-Host ("  [info] port " + $port + " still listening (pid " + $busy[0].OwningProcess + ")") -ForegroundColor DarkGray }
}

Write-Host ""
if ($script:failures -eq 0) {
    Write-Host ("All ENet checks passed (" + $okCount + " inside the suite).") -ForegroundColor Green
    exit 0
} else {
    Write-Host "$($script:failures) check(s) failed." -ForegroundColor Red
    exit 1
}
