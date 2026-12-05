param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$Output = "$PSScriptRoot\dist"
)

$ErrorActionPreference = "Stop"
$project = Join-Path $PSScriptRoot "src\DualLink\DualLink.csproj"

dotnet test (Join-Path $PSScriptRoot "tests\DualLink.Tests\DualLink.Tests.csproj") -c $Configuration
if ($LASTEXITCODE -ne 0) { throw "tests failed with exit code $LASTEXITCODE" }

if (Test-Path $Output) { Remove-Item $Output -Recurse -Force }

dotnet publish $project -c $Configuration -r $Runtime -o $Output `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$exe = Join-Path $Output "DualLink.exe"
Get-ChildItem $Output | Where-Object { $_.FullName -ne $exe } | Remove-Item -Recurse -Force

# Virtual NIC tools (dist\tun): tun2socks (GPL-3.0, run as a separate process) and Wintun (WireGuard LLC
# prebuilt-binary license, redistributable alongside software that uses it via its API). Pinned + hash-checked,
# cached in .tools so rebuilds work offline.
$tools = @(
    @{ Url = "https://github.com/xjasonlyu/tun2socks/releases/download/v2.7.0/tun2socks-windows-amd64.zip"
       Sha256 = "c5d46e9452f6c9cc7c15ab9158d6d6a0169ceecd6bca019ce476b49337d2be43"
       Entry = "tun2socks-windows-amd64.exe"; Target = "tun2socks.exe" },
    @{ Url = "https://www.wintun.net/builds/wintun-0.14.1.zip"
       Sha256 = "07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51"
       Entry = "wintun/bin/amd64/wintun.dll"; Target = "wintun.dll" }
)
$cache = Join-Path $PSScriptRoot ".tools"
$tunDir = Join-Path $Output "tun"
New-Item -ItemType Directory -Force $cache, $tunDir | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
foreach ($t in $tools) {
    $zip = Join-Path $cache (Split-Path $t.Url -Leaf)
    if (-not (Test-Path $zip) -or (Get-FileHash $zip -Algorithm SHA256).Hash -ne $t.Sha256) {
        Write-Host "Downloading $($t.Url)"
        Invoke-WebRequest $t.Url -OutFile $zip -UseBasicParsing
    }
    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash
    if ($hash -ne $t.Sha256) { Remove-Item $zip; throw "SHA-256 mismatch for $($t.Url): $hash" }
    $archive = [System.IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $entry = $archive.Entries | Where-Object { $_.FullName -eq $t.Entry }
        if (-not $entry) { throw "$($t.Entry) not found in $zip" }
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $tunDir $t.Target), $true)
    } finally { $archive.Dispose() }
}
Copy-Item (Join-Path $PSScriptRoot "THIRD-PARTY.txt") $tunDir -ErrorAction SilentlyContinue

$size = [math]::Round((Get-Item $exe).Length / 1MB, 1)
Write-Host "Built $exe ($size MB) + $tunDir" -ForegroundColor Green
