[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Apk,
    [Parameter(Mandatory)][string]$BuildTools,
    [string]$SigningCertificateSha256,
    [ValidateSet('arm64-v8a', 'armeabi-v7a')][string]$Abi = 'arm64-v8a',
    [switch]$RequireCompressedNativeLibraries
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$apkPath = (Get-Item -LiteralPath $Apk).FullName
$properties = ([xml](Get-Content -Raw (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup
$project = ([xml](Get-Content -Raw (Join-Path $root 'src/DiTunnel.Android/DiTunnel.Android.csproj'))).Project.PropertyGroup
$version = ([string]$properties.AndroidVersion).Trim()
$minimumSdk = ([string]$properties.AndroidMinimumApiLevel).Trim()
$targetSdk = ([string]$project.TargetFramework -split '-android')[1].Split('.')[0]

$badging = & (Join-Path $BuildTools 'aapt.exe') dump badging $apkPath
if ($LASTEXITCODE -ne 0) { throw 'Could not read APK metadata.' }
foreach ($expected in @(
    "name='$($project.ApplicationId)'", "versionCode='$($project.ApplicationVersion)'",
    "versionName='$version'", "sdkVersion:'$minimumSdk'",
    "targetSdkVersion:'$targetSdk'"
)) {
    if (-not ($badging -cmatch [regex]::Escape($expected))) { throw "Missing APK metadata: $expected" }
}
if (-not ($badging -cmatch "^native-code: '$([regex]::Escape($Abi))'\s*$")) { throw "Expected only the $Abi ABI." }

if ($RequireCompressedNativeLibraries) {
    $manifest = & (Join-Path $BuildTools 'aapt.exe') dump xmltree $apkPath AndroidManifest.xml
    if ($LASTEXITCODE -ne 0 -or -not ($manifest -match 'android:extractNativeLibs.*0xffffffff\s*$')) {
        throw 'APK must extract compressed native libraries during installation.'
    }
    & python (Join-Path $PSScriptRoot 'Compress-AndroidApk.py') --check $apkPath
    if ($LASTEXITCODE -ne 0) { throw 'Invalid Android release compression profile.' }
}

$archive = [IO.Compression.ZipFile]::OpenRead($apkPath)
try {
    foreach ($entry in @('assets/geoip.dat', 'assets/geosite.dat', "lib/$Abi/libgojni.so", "lib/$Abi/libditunnel-awg.so")) {
        if (-not $archive.GetEntry($entry)) { throw "Missing APK entry: $entry" }
    }
    # Verify all native libraries, not merely the APK metadata or entry names.
    $elmClass = if ($Abi -eq 'armeabi-v7a') { 1 } else { 2 }
    $machine = if ($Abi -eq 'armeabi-v7a') { 40 } else { 183 }
    foreach ($entry in $archive.Entries | Where-Object { $_.FullName -match '^lib/[^/]+/[^/]+\.so$' }) {
        if (-not $entry.FullName.StartsWith("lib/$Abi/")) { throw "Unexpected native ABI: $($entry.FullName)" }
        $reader = [IO.BinaryReader]::new($entry.Open())
        try {
            $header = $reader.ReadBytes(20)
            if ($header.Length -ne 20 -or $header[0] -ne 0x7f -or $header[1] -ne 69 -or $header[2] -ne 76 -or $header[3] -ne 70 -or
                $header[4] -ne $elmClass -or $header[5] -ne 1 -or ([int]$header[18] -bor ([int]$header[19] -shl 8)) -ne $machine) {
                throw "Invalid ELF architecture: $($entry.FullName)"
            }
        } finally { $reader.Dispose() }
    }
} finally {
    $archive.Dispose()
}

& (Join-Path $BuildTools 'zipalign.exe') -c -P 16 4 $apkPath
if ($LASTEXITCODE -ne 0) { throw 'APK zipalign verification failed.' }

$signature = & (Join-Path $BuildTools 'apksigner.bat') verify --verbose --print-certs $apkPath
if ($LASTEXITCODE -ne 0) { throw 'APK signature verification failed.' }
$signature | Write-Output
if ($PSBoundParameters.ContainsKey('SigningCertificateSha256')) {
    $certificate = ($SigningCertificateSha256 -replace '[:\s]', '').ToLowerInvariant()
    $signers = @($signature -match '^Signer #\d+ certificate SHA-256 digest: ')
    if ($certificate -notmatch '^[a-f0-9]{64}$' -or $signers.Count -ne 1 -or
        $signers[0] -ne "Signer #1 certificate SHA-256 digest: $certificate") {
        throw 'APK is not signed with the configured release certificate.'
    }
}
