# DualLink diagnostics. Run on the Windows PC while DualLink is running (tray mode: Balance LAN + phone).
#   powershell -ExecutionPolicy Bypass -File .\diagnose.ps1
# Writes diagnose-<time>.txt next to this script.

param(
    [int]$Port = 7890,
    [string]$TestUrl = "https://huggingface.co/Qwen/Qwen2.5-0.5B-Instruct-GGUF/resolve/main/qwen2.5-0.5b-instruct-q2_k.gguf",
    [int]$Parallel = 6,
    [int]$MaxSeconds = 60
)

$ErrorActionPreference = "Continue"
$proxy = "http://127.0.0.1:$Port"
$out = Join-Path $PSScriptRoot ("diagnose-" + (Get-Date -Format "yyyyMMdd-HHmmss") + ".txt")
$lines = New-Object System.Collections.Generic.List[string]

function Section($title) { $lines.Add(""); $lines.Add("===== $title ====="); Write-Host "== $title" -ForegroundColor Cyan }
function Add($text) { foreach ($l in ($text | Out-String -Width 220).TrimEnd() -split "`r?`n") { $lines.Add($l) } }

Section "System"
Add "Time: $(Get-Date -Format o)"
Add "OS: $([Environment]::OSVersion.VersionString)"
Add "User: $env:USERNAME  Admin: $(([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))"

Section "DualLink process and listener"
Add (Get-Process DualLink -ErrorAction SilentlyContinue | Select-Object Id, Path, StartTime | Format-List)
Add (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | Select-Object LocalAddress, LocalPort, OwningProcess | Format-Table)

$listener = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
if ($listener) {
    $owner = Get-Process -Id $listener.OwningProcess -ErrorAction SilentlyContinue
    Add "Port $Port is owned by: $($owner.ProcessName) (pid $($listener.OwningProcess)) $($owner.Path)"
    if ($owner.ProcessName -ne "DualLink") { Add "WARNING: port $Port is NOT DualLink (Clash/v2rayN use 7890 by default)." }
} else { Add "WARNING: nothing listens on port $Port" }
Add (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | ForEach-Object {
    $p = Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue; "  listener $($_.LocalAddress):$Port -> $($p.ProcessName) pid $($_.OwningProcess)" })
Add "Other proxy-like processes:"
Add (Get-Process | Where-Object { $_.ProcessName -match "clash|v2ray|xray|sing-box|mihomo|proxifier|netch|nekoray|hiddify" } | Select-Object ProcessName, Id, Path | Format-Table -AutoSize)
Add "Environment: HTTP_PROXY=$env:HTTP_PROXY HTTPS_PROXY=$env:HTTPS_PROXY ALL_PROXY=$env:ALL_PROXY"
Add "WinINet proxy: $((Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings' -ErrorAction SilentlyContinue | Select-Object ProxyEnable, ProxyServer | Out-String).Trim())"

Section "DualLink settings (key masked)"
$settingsPath = Join-Path $env:APPDATA "DualLink\settings.json"
$settings = $null
if (Test-Path $settingsPath) {
    $settings = Get-Content $settingsPath -Raw | ConvertFrom-Json
    if ($settings.PhoneKey) { $settings.PhoneKey = "***" }
    Add ($settings | Format-List)
} else { Add "No settings at $settingsPath" }
if ($settings -and $settings.Mode -ne "Balance") { Add "WARNING: mode is $($settings.Mode), not Balance - the throughput test will only use one link." }

Section "Adapters"
Add (Get-NetAdapter | Where-Object Status -eq Up | Select-Object Name, InterfaceDescription, ifIndex, LinkSpeed | Format-Table -AutoSize)
Add (Get-NetIPConfiguration | Where-Object { $_.NetAdapter.Status -eq "Up" } | ForEach-Object {
    [pscustomobject]@{
        Alias   = $_.InterfaceAlias
        Index   = $_.InterfaceIndex
        IPv4    = ($_.IPv4Address.IPAddress -join ",")
        Gateway = ($_.IPv4DefaultGateway.NextHop -join ",")
        DNS     = ($_.DNSServer | Where-Object AddressFamily -eq 2 | ForEach-Object { $_.ServerAddresses } ) -join ","
    } } | Format-Table -AutoSize)

Section "Default routes (lower RouteMetric+InterfaceMetric wins)"
Add (Get-NetRoute -DestinationPrefix 0.0.0.0/0 -ErrorAction SilentlyContinue |
    Select-Object InterfaceAlias, ifIndex, NextHop, RouteMetric, InterfaceMetric,
        @{n = "Total"; e = { $_.RouteMetric + $_.InterfaceMetric } }, PolicyStore | Format-Table -AutoSize)
Add (Get-NetRoute -DestinationPrefix ::/0 -ErrorAction SilentlyContinue |
    Select-Object InterfaceAlias, NextHop, RouteMetric, InterfaceMetric | Format-Table -AutoSize)

Section "IPv6 binding per adapter"
Add (Get-NetAdapterBinding -ComponentID ms_tcpip6 | Select-Object Name, Enabled | Format-Table -AutoSize)

Section "Phone (ProxyApp)"
if ($settings -and $settings.PhoneHost) {
    $t = Test-NetConnection $settings.PhoneHost -Port $settings.PhoneSocksPort -WarningAction SilentlyContinue
    Add "SOCKS $($settings.PhoneHost):$($settings.PhoneSocksPort) reachable: $($t.TcpTestSucceeded) via $($t.InterfaceAlias) src $($t.SourceAddress.IPAddress)"
    Add ("Info: " + (curl.exe -s -m 5 "http://$($settings.PhoneHost):$($settings.PhoneHttpPort)/proxyapp/info"))
} else { Add "Phone host not set" }

Section "Public IP / ISP"
Add ("No proxy (IPv4):  " + (curl.exe -s -4 -m 10 https://ipinfo.io/org))
Add ("No proxy (any):   " + (curl.exe -s -m 10 https://api64.ipify.org))
for ($i = 1; $i -le 6; $i++) {
    Add ("Via DualLink #$i`: " + (curl.exe -s -m 15 -x $proxy https://ipinfo.io/org))
}

Section "Plain HTTP through DualLink (headers + first bytes)"
$tmp = Join-Path $env:TEMP "duallink-http-test.bin"
Add (curl.exe -s -m 10 -x $proxy -D - -o $tmp -r 0-999 http://cachefly.cachefly.net/100mb.test)
if (Test-Path $tmp) {
    $bytes = [IO.File]::ReadAllBytes($tmp)
    Add "Body length: $($bytes.Length)"
    Add ("Body text: " + ([Text.Encoding]::ASCII.GetString($bytes, 0, [math]::Min(200, $bytes.Length)) -replace "[^\x20-\x7E]", "."))
    Remove-Item $tmp -ErrorAction SilentlyContinue
}
Add "Same URL without proxy:"
Add (curl.exe -s -m 10 -D - -o NUL -r 0-999 http://cachefly.cachefly.net/100mb.test)

Section "Throughput: $Parallel parallel downloads through DualLink ($TestUrl, max $MaxSeconds s)"
$before = @{}
Get-NetAdapterStatistics | ForEach-Object { $before[$_.Name] = $_.ReceivedBytes }
$sw = [Diagnostics.Stopwatch]::StartNew()
$jobs = 1..$Parallel | ForEach-Object {
    Start-Job -ArgumentList $proxy, $TestUrl, $MaxSeconds {
        param($p, $u, $m)
        curl.exe -s -L -x $p -m $m -o NUL -w "%{http_code} %{size_download} %{speed_download}" $u
    }
}
$jobs | Wait-Job -Timeout ($MaxSeconds + 15) | Out-Null
$sw.Stop()
$results = $jobs | Receive-Job
$jobs | Remove-Job -Force
$secs = [math]::Max($sw.Elapsed.TotalSeconds, 0.1)
Add "Elapsed: $([math]::Round($secs,1)) s"
$i = 0
foreach ($r in $results) { $i++; Add "  job $i (http size B/s): $r" }
Add ""
Add "Received per adapter during the test:"
Get-NetAdapterStatistics | ForEach-Object {
    $delta = $_.ReceivedBytes - $before[$_.Name]
    if ($delta -gt 1MB) {
        Add ("  {0,-30} {1,8:N1} MB  {2,6:N2} MB/s" -f $_.Name, ($delta / 1MB), ($delta / 1MB / $secs))
    }
}

$lines | Set-Content -Path $out -Encoding UTF8
Write-Host "Saved $out" -ForegroundColor Green
