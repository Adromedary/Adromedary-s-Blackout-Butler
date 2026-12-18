# ups_probe.ps1 - v2, for serial (COM port) UPS units such as SVC over a CH340 cable.
#
# SAFE: sends QUERY commands only. Commands that make a UPS *do* something are never sent:
#   T / TL / T<n> (battery test), S<n> / S<n>R<m> (shutdown), C / CT (cancel),
#   and a bare "Q" (toggles the beeper on Megatec units).
#
# Run (auto-picks the USB-serial port):
#   powershell -ExecutionPolicy Bypass -File ups_probe.ps1
# Force a port:
#   powershell -ExecutionPolicy Bypass -File ups_probe.ps1 -Port COM5
# Live power-cut test (pull the UPS plug from the wall while it runs):
#   powershell -ExecutionPolicy Bypass -File ups_probe.ps1 -Watch
#
# Close the UPS vendor software first (tray icon AND its Windows service), or the port will be busy.

param(
    [string]$Port,
    [switch]$Watch,
    [int]$WatchSeconds = 90
)

$ErrorActionPreference = 'Stop'
$out = Join-Path ([Environment]::GetFolderPath('Desktop')) 'ups_probe.txt'
Remove-Item $out -ErrorAction SilentlyContinue
function W([string]$s) { Add-Content -Path $out -Value $s -Encoding UTF8; Write-Host $s }

W "=== UPS serial probe v2  $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') ==="

# ------------------------------------------------------------------ 1. COM ports
W "`n--- 1. COM ports on this PC ---"
$ports = Get-CimInstance Win32_PnPEntity -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match '\((COM\d+)\)' } |
    ForEach-Object {
        $null = $_.Name -match '\((COM\d+)\)'
        [pscustomobject]@{ Port = $Matches[1]; Name = $_.Name; Status = $_.Status; Id = $_.DeviceID }
    }
$ports | Format-Table Port, Status, Name, Id -AutoSize | Out-String -Width 300 | ForEach-Object { W $_ }

if (-not $Port) {
    $pick = $ports | Where-Object { $_.Name -match 'CH34|USB-SERIAL|Prolific|CP210|FTDI|USB Serial' } | Select-Object -First 1
    if (-not $pick) { $pick = $ports | Select-Object -First 1 }
    if (-not $pick) { W "No COM ports found. Is the UPS cable plugged in?"; exit 1 }
    $Port = $pick.Port
}
W "Using port: $Port"

# ------------------------------------------------------------------ helpers
function Open-Port([string]$name, [int]$baud, [bool]$dtr) {
    $sp = New-Object System.IO.Ports.SerialPort $name, $baud, 'None', 8, 'One'
    $sp.Handshake    = 'None'
    $sp.DtrEnable    = $dtr      # many UPS cables draw power from DTR
    $sp.RtsEnable    = $false
    $sp.ReadTimeout  = 500
    $sp.WriteTimeout = 500
    $sp.NewLine      = "`r"
    $sp.Open()
    Start-Sleep -Milliseconds 300
    $sp.DiscardInBuffer()
    return $sp
}

# Sends "<cmd>\r", collects bytes until \r or timeout. Returns text + hex.
function Send-Query($sp, [string]$cmd, [int]$timeoutMs = 1500) {
    $sp.DiscardInBuffer()
    $sp.Write($cmd + "`r")
    $bytes = New-Object System.Collections.Generic.List[byte]
    $sw = [Diagnostics.Stopwatch]::StartNew()
    :rx while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
        while ($sp.BytesToRead -gt 0) {
            $b = $sp.ReadByte()
            if ($b -eq 13) { break rx }
            $bytes.Add([byte]$b)
        }
        Start-Sleep -Milliseconds 15
    }
    $arr  = $bytes.ToArray()
    $text = -join ($arr | ForEach-Object { if ($_ -ge 32 -and $_ -lt 127) { [char]$_ } else { '.' } })
    $hex  = ($arr | ForEach-Object { $_.ToString('X2') }) -join ' '
    [pscustomobject]@{ Cmd = $cmd; Text = $text; Hex = $hex; Ms = $sw.ElapsedMilliseconds; Len = $arr.Length }
}

$bitNames = @(
    'Utility FAIL (on battery)',   # b7
    'Battery LOW',                 # b6
    'Bypass / Boost-Buck active',  # b5
    'UPS FAILED',                  # b4
    'Type: standby/offline (0 = online/line-int)',  # b3
    'Self-test running',           # b2
    'Shutdown active',             # b1
    'Beeper ON'                    # b0
)
function Decode-Q1([string]$r) {
    if ($r -notmatch '^\((\S+)\s+(\S+)\s+(\S+)\s+(\S+)\s+(\S+)\s+(\S+)\s+(\S+)\s+([01]{8})') { return $null }
    [pscustomobject]@{
        InV = $Matches[1]; FaultV = $Matches[2]; OutV = $Matches[3]; LoadPct = $Matches[4]
        Hz  = $Matches[5]; BattV  = $Matches[6]; TempC = $Matches[7]; Bits = $Matches[8]
        OnBattery = ($Matches[8][0] -eq '1'); BattLow = ($Matches[8][1] -eq '1')
    }
}

# ------------------------------------------------------------------ 2. find baud / handshake
W "`n--- 2. Finding the right serial settings (sending Q1 status query) ---"
$sp = $null; $found = $null
$tries = @(
    @{ Baud = 2400; Dtr = $true  },
    @{ Baud = 2400; Dtr = $false },
    @{ Baud = 9600; Dtr = $true  },
    @{ Baud = 9600; Dtr = $false }
)
foreach ($t in $tries) {
    try { $sp = Open-Port $Port $t.Baud $t.Dtr }
    catch [System.UnauthorizedAccessException] {
        W "!! $Port is BUSY - another program has it open (almost certainly the UPS vendor app or its service)."
        W "   Close it from the tray, stop its service in services.msc, then run this again."
        exit 1
    }
    catch { W "!! Could not open ${Port}: $($_.Exception.Message)"; exit 1 }

    $r = Send-Query $sp 'Q1'
    W ("  {0,4} baud, DTR={1,-5} -> [{2}]  ({3} bytes, {4} ms)" -f $t.Baud, $t.Dtr, $r.Text, $r.Len, $r.Ms)
    if ($r.Text.StartsWith('(')) { $found = $t; break }
    $sp.Close(); $sp.Dispose(); $sp = $null
}

if (-not $found) {
    W "`nNo valid reply to Q1 on any setting. Possible causes:"
    W "  - wrong port (try -Port COMx with the other ports listed above)"
    W "  - UPS uses a different protocol (send me this file anyway)"
    W "  - UPS comms port disabled / cable faulty"
    exit 1
}
W "`n>> Works at $($found.Baud) baud, DTR=$($found.Dtr)"

# ------------------------------------------------------------------ 3. dump every read-only query
W "`n--- 3. All read-only queries (Megatec + Voltronic families) ---"
$queries = [ordered]@{
    'Q1'   = 'Megatec status: in V, fault V, out V, load %, Hz, batt V, temp, status bits'
    'F'    = 'Megatec ratings: rated V, rated A, battery V, Hz'
    'I'    = 'Megatec identity: company, model, firmware'
    'QS'   = 'Alt status (Mustek-style)'
    'M'    = 'Voltronic protocol ID'
    'QPI'  = 'Voltronic protocol ID'
    'QMOD' = 'Voltronic mode: P=power-on S=standby Y=bypass L=line B=battery T=test F=fault D=shutdown'
    'QGS'  = 'Voltronic general status (online UPS)'
    'QRI'  = 'Voltronic rated info'
    'QMD'  = 'Voltronic model data'
    'QBV'  = 'Voltronic battery voltage / % / runtime'
    'QFS'  = 'Voltronic last fault'
    'QWS'  = 'Voltronic warning status'
    'QID'  = 'Serial number'
    'QVFW' = 'Firmware version'
}
foreach ($k in $queries.Keys) {
    $r = Send-Query $sp $k
    $echo = ($r.Text -eq $k)   # Megatec units echo unknown commands back
    $state = if ($r.Len -eq 0) { 'no reply' } elseif ($echo) { 'echoed = not supported' } else { 'REPLY' }
    W ("{0,-5} {1,-24} [{2}]" -f $k, $state, $r.Text)
    if ($r.Len -gt 0 -and -not $echo) { W ("      hex: {0}" -f $r.Hex) }
    W ("      ({0})" -f $queries[$k])
    Start-Sleep -Milliseconds 250
}

# ------------------------------------------------------------------ 4. decoded snapshot
W "`n--- 4. Decoded Q1 snapshot ---"
$q = Decode-Q1 (Send-Query $sp 'Q1').Text
if ($q) {
    W ("Input voltage   : {0} V" -f $q.InV)
    W ("Output voltage  : {0} V" -f $q.OutV)
    W ("Load            : {0} %" -f $q.LoadPct)
    W ("Frequency       : {0} Hz" -f $q.Hz)
    W ("Battery voltage : {0} V  (per-cell or total, depends on model - F's battery V tells us which)" -f $q.BattV)
    W ("Temperature     : {0} C" -f $q.TempC)
    W ("Status bits     : {0}" -f $q.Bits)
    for ($i = 0; $i -lt 8; $i++) {
        W ("   b{0} {1}  {2}" -f (7 - $i), $q.Bits[$i], $bitNames[$i])
    }
} else { W "Q1 reply did not match the standard format - raw dump above is what matters." }

# ------------------------------------------------------------------ 5. live power-cut test
if ($Watch) {
    W "`n--- 5. LIVE WATCH ($WatchSeconds s) ---"
    W ">>> Pull the UPS plug from the WALL now. Plug it back in after ~30 s. <<<"
    $prev = $null
    $end = (Get-Date).AddSeconds($WatchSeconds)
    while ((Get-Date) -lt $end) {
        $raw = (Send-Query $sp 'Q1').Text
        $mode = (Send-Query $sp 'QMOD').Text
        $d = Decode-Q1 $raw
        if ($d) {
            $state = if ($d.OnBattery) { 'ON BATTERY' } else { 'mains' }
            if ($d.BattLow) { $state += ' + LOW' }
            $mark = if ($prev -and $prev -ne $state) { '  <== CHANGED' } else { '' }
            W ("{0:HH:mm:ss}  {1,-16} in={2,6}V out={3,6}V load={4,3}% batt={5,6}V bits={6} qmod=[{7}]{8}" -f `
               (Get-Date), $state, $d.InV, $d.OutV, $d.LoadPct, $d.BattV, $d.Bits, $mode, $mark)
            $prev = $state
        } else {
            W ("{0:HH:mm:ss}  raw=[{1}] qmod=[{2}]" -f (Get-Date), $raw, $mode)
        }
        Start-Sleep -Seconds 2
    }
}

$sp.Close(); $sp.Dispose()
W "`nSaved to: $out"
