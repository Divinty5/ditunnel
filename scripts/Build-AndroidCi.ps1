[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RuntimeDirectory,
    [Parameter(Mandatory)][string]$AndroidSdkDirectory,
    [Parameter(Mandatory)][string]$JavaSdkDirectory,
    [ValidateSet('android-arm64','android-arm')][string]$RuntimeIdentifier = 'android-arm64'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$runtime = Get-Content -Raw (Join-Path $root 'eng/android-runtime.json') | ConvertFrom-Json
$runtimeDirectory = [IO.Path]::GetFullPath($RuntimeDirectory)
$libXrayDirectory = Join-Path $runtimeDirectory 'libxray'
$abi = if ($RuntimeIdentifier -eq 'android-arm') { 'armeabi-v7a' } else { 'arm64-v8a' }
$architecture = if ($RuntimeIdentifier -eq 'android-arm') { 'arm32' } else { 'arm64' }
$aar = Join-Path $libXrayDirectory $runtime.libXray.aar
$archive = Join-Path $runtimeDirectory $runtime.libXray.asset
New-Item -ItemType Directory -Path $runtimeDirectory -Force | Out-Null

if ($RuntimeIdentifier -eq 'android-arm64' -and -not (Test-Path -LiteralPath $aar -PathType Leaf)) {
    if (-not (Test-Path -LiteralPath $archive -PathType Leaf)) {
        & curl.exe --fail --location --retry 3 --remove-on-error --output $archive $runtime.libXray.url
        if ($LASTEXITCODE -ne 0) { throw 'Could not download libXray.' }
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $runtime.libXray.sha256) {
        Remove-Item -LiteralPath $archive -Force
        throw 'libXray archive SHA-256 mismatch.'
    }
    Expand-Archive -LiteralPath $archive -DestinationPath $libXrayDirectory -Force
}

& (Join-Path $PSScriptRoot 'Install-Xray.ps1') -ManifestPath (Join-Path $root 'eng/xray-android-geodata-version.json')
& (Join-Path $PSScriptRoot 'Install-CountryGeoIp.ps1')
& (Join-Path $PSScriptRoot 'Build-AmneziaWG.ps1')
& (Join-Path $PSScriptRoot 'Build-AndroidAwgBridge.ps1') -EnvironmentRoot $runtimeDirectory -Abi $abi
$env:DITUNNEL_ANDROID_TARGET_ABI = $abi
$env:DITUNNEL_LIBXRAY_ARM32_SHA256 = ''
if ($RuntimeIdentifier -eq 'android-arm') {
    $aar = Join-Path $libXrayDirectory 'arm32/libXray.aar'
    & (Join-Path $PSScriptRoot 'Build-AndroidLibXrayArm32.ps1') -EnvironmentRoot $runtimeDirectory -AndroidSdkDirectory $AndroidSdkDirectory -JavaSdkDirectory $JavaSdkDirectory -OutputAar $aar
    $env:DITUNNEL_LIBXRAY_ARM32_SHA256 = (Get-FileHash -LiteralPath $aar -Algorithm SHA256).Hash
}

$output = Join-Path $root 'artifacts/android/ci'
$publishDirectory = Join-Path $output "publish-$architecture"
$buildTools = Join-Path $AndroidSdkDirectory 'build-tools/36.0.0'
$settingsDirectory = Join-Path $runtimeDirectory 'android-app-settings'
New-Item -ItemType Directory -Path $settingsDirectory -Force | Out-Null
$env:JAVA_HOME = $JavaSdkDirectory
$env:DITUNNEL_LIBXRAY_AAR = $aar
$env:DITUNNEL_ANDROID_AWG_ROOT = Join-Path $runtimeDirectory 'amneziawg/native'

dotnet publish (Join-Path $root 'src/DiTunnel.Android/DiTunnel.Android.csproj') -c Release -r $RuntimeIdentifier -o $publishDirectory `
    "-p:AndroidSdkDirectory=$AndroidSdkDirectory" "-p:JavaSdkDirectory=$JavaSdkDirectory" `
    -p:AndroidSdkBuildToolsVersion=36.0.0 -p:AndroidKeyStore=false "-p:AppSettingsDirectory=$settingsDirectory"
if ($LASTEXITCODE -ne 0) { throw 'Android publish failed.' }

$project = ([xml](Get-Content -Raw (Join-Path $root 'src/DiTunnel.Android/DiTunnel.Android.csproj'))).Project.PropertyGroup
$appId = $project.ApplicationId
$signedApk = Join-Path $publishDirectory "$appId-Signed.apk"
& (Join-Path $PSScriptRoot 'Test-AndroidApk.ps1') -Apk $signedApk -BuildTools $buildTools -Abi $abi -RequireCompressedNativeLibraries

$properties = ([xml](Get-Content -Raw (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup
$version = ([string]$properties.AndroidVersion).Trim()
$name = "Di-Tunnel-$version-$architecture-ci.apk"
$apk = Join-Path $output $name
Copy-Item -LiteralPath $signedApk -Destination $apk -Force
$hash = (Get-FileHash -LiteralPath $apk -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath "$apk.sha256" -Value "$hash  $name" -Encoding ascii
