[CmdletBinding()]
param([string]$CompilerPath, [switch]$Test, [ValidateSet('x64', 'x86')][string]$Architecture = 'x64')
$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$versionNode = ([xml](Get-Content -Raw (Join-Path $repositoryRoot 'Directory.Build.props'))).Project.PropertyGroup.WindowsVersion |
    Where-Object { $_ } |
    Select-Object -First 1
if (-not $versionNode) { throw 'WindowsVersion is missing from Directory.Build.props.' }
$version = $versionNode.Trim()
$publishDir = Join-Path $repositoryRoot "artifacts\windows\$version\$Architecture\client"
if (-not $CompilerPath) {
    $candidates = @((Join-Path $repositoryRoot '.tools\inno\ISCC.exe'), "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 7\ISCC.exe")
    $CompilerPath = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (-not $CompilerPath) { throw 'Install Inno Setup (https://jrsoftware.org/isdl.php) or pass -CompilerPath to ISCC.exe.' }
& (Join-Path $PSScriptRoot 'Install-Xray.ps1') -Architecture $Architecture
& (Join-Path $PSScriptRoot 'Install-CountryGeoIp.ps1')
& (Join-Path $PSScriptRoot 'Build-AmneziaWG.ps1') -Architecture $Architecture -Test:$Test
if ($Test) { & (Join-Path $PSScriptRoot 'Build-ShellIcon.ps1') -Architecture $Architecture -Test }
dotnet publish (Join-Path $repositoryRoot 'src\DiTunnel.Desktop\DiTunnel.Desktop.csproj') -c Release -r "win-$Architecture" --self-contained true "-p:PlatformTarget=$Architecture" -p:DebugType=None -p:DebugSymbols=false -o $publishDir
if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed.' }
$requiredFiles = @( 'Di-Tunnel.exe', 'Di-Tunnel.NetworkHost.exe', 'Di-Tunnel.NetworkHost.dll', 'Di-Tunnel.NetworkHost.deps.json', 'Di-Tunnel.NetworkHost.runtimeconfig.json', 'Runtime\xray.exe', 'Runtime\wintun.dll', 'Runtime\geoip.dat', 'Runtime\country-geoip.dat', 'Runtime\geosite.dat', 'Runtime\AmneziaWG\ditunnel-awg.exe', 'Runtime\AmneziaWG\ditunnel-awg.exe.sha256', 'Runtime\AmneziaWG\THIRD-PARTY-NOTICES.txt')
$requiredFiles += @('DiTunnel.ShellIcon.dll', 'Licenses\ShellIcon\LICENSE-MINHOOK.txt', 'Licenses\ShellIcon\THIRD-PARTY-NOTICES.txt')
foreach ($required in $requiredFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $publishDir $required))) { throw "Missing published file: $required" }
}
# Inspect the actual PE machine headers; a misleading filename alone is not sufficient.
$expectedMachine = if ($Architecture -eq 'x86') { 0x014c } else { 0x8664 }
foreach ($relative in @('Di-Tunnel.exe', 'Di-Tunnel.NetworkHost.exe', 'Runtime\xray.exe', 'Runtime\wintun.dll', 'Runtime\AmneziaWG\ditunnel-awg.exe', 'coreclr.dll', 'libSkiaSharp.dll', 'libHarfBuzzSharp.dll', 'DiTunnel.ShellIcon.dll')) {
    $stream = [IO.File]::OpenRead((Join-Path $publishDir $relative))
    $reader = [IO.BinaryReader]::new($stream)
    try {
        if ($reader.ReadUInt16() -ne 0x5a4d) { throw "Invalid PE: $relative" }
        $stream.Position = 0x3c
        $stream.Position = $reader.ReadUInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne $expectedMachine) {
            throw "Wrong machine architecture in $relative for $Architecture"
        }
    } finally { $reader.Dispose() }
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Repair-DiTunnelNetwork.ps1') -Destination $publishDir
& $CompilerPath "/DAppVersion=$version" "/DAppArchitecture=$Architecture" "/DPublishDir=$publishDir" (Join-Path $repositoryRoot 'installer\DiTunnel.iss')
if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
$installer = Join-Path $repositoryRoot "artifacts\installer\Di-Tunnel-$version-Setup-$Architecture.exe"
$digest = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath "$installer.sha256" -Value "$digest  $([IO.Path]::GetFileName($installer))" -Encoding ascii
Write-Output "Installer: $installer"
