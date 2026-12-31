[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$EnvironmentRoot,
    [Parameter(Mandatory)][string]$AndroidSdkDirectory,
    [Parameter(Mandatory)][string]$JavaSdkDirectory,
    [Parameter(Mandatory)][string]$OutputAar
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$runtime = Get-Content -LiteralPath (Join-Path $repositoryRoot 'eng/android-runtime.json') -Raw | ConvertFrom-Json
$native = $runtime.libXray.arm32SourceBuild
$root = [IO.Path]::GetFullPath($EnvironmentRoot)
$ndkRoot = Join-Path $root "android-ndk-$($runtime.ndk.version)"
if (-not (Test-Path -LiteralPath (Join-Path $ndkRoot 'toolchains/llvm/prebuilt/windows-x86_64/bin/clang.exe'))) {
    throw 'Prepare the pinned Android NDK using Build-AndroidAwgBridge.ps1 first.'
}

$versionRoot = Join-Path $root "libxray-source-tools/$($native.goVersion)"
$go = Join-Path $versionRoot 'go/bin/go.exe'
if (-not (Test-Path -LiteralPath $go)) {
    New-Item -ItemType Directory -Force -Path $versionRoot | Out-Null
    $archive = Join-Path $versionRoot $native.goArchive
    if (-not (Test-Path -LiteralPath $archive)) {
        & curl.exe --fail --location --retry 3 --remove-on-error --output $archive $native.goUrl
        if ($LASTEXITCODE -ne 0) { throw 'Could not download the pinned libXray Go toolchain.' }
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $native.goSha256) {
        Remove-Item -LiteralPath $archive -Force
        throw 'libXray Go toolchain SHA-256 mismatch.'
    }
    Expand-Archive -LiteralPath $archive -DestinationPath $versionRoot -Force
}
if ((& $go version | Out-String) -notmatch [regex]::Escape("go version $($native.goVersion) windows/amd64")) {
    throw 'Unexpected libXray Go toolchain.'
}

# Use a fresh checkout for every build. The release tag must resolve to the
# recorded source commit; do not build arbitrary pre-existing files in a cache.
$temporary = Join-Path $root ("libxray-source-build/" + [Guid]::NewGuid().ToString('N'))
$source = Join-Path $temporary 'source'
$toolBin = Join-Path $temporary 'bin'
$aar = Join-Path $temporary 'libXray.aar'
New-Item -ItemType Directory -Force -Path $temporary, $toolBin | Out-Null
$variables = @{
    PATH = (Join-Path $versionRoot 'go/bin') + ';' + $toolBin + ';' + (Join-Path $JavaSdkDirectory 'bin') + ';' + $env:PATH
    GOTOOLCHAIN = 'local'; GOWORK = 'off'; GOOS = 'windows'; GOARCH = 'amd64'
    GOARM = '7'; GOFLAGS = ''; GOBIN = $toolBin; CGO_ENABLED = '1'
    GOCACHE = (Join-Path $root 'libxray-go-cache/build')
    GOMODCACHE = (Join-Path $root 'libxray-go-cache/modules')
    GOPATH = (Join-Path $root 'libxray-go-cache/workspace')
    ANDROID_HOME = $AndroidSdkDirectory; ANDROID_SDK_ROOT = $AndroidSdkDirectory
    ANDROID_NDK_HOME = $ndkRoot; ANDROID_NDK_ROOT = $ndkRoot
    JAVA_HOME = $JavaSdkDirectory
}
$previous = @{}
foreach ($name in $variables.Keys) {
    $previous[$name] = [Environment]::GetEnvironmentVariable($name)
    [Environment]::SetEnvironmentVariable($name, $variables[$name])
}
try {
    & git clone --depth 1 --branch $runtime.libXray.version https://github.com/XTLS/libXray.git $source
    if ($LASTEXITCODE -ne 0) { throw 'Could not fetch the pinned libXray source.' }
    if ((& git -C $source rev-parse HEAD | Out-String).Trim() -ne $runtime.libXray.commit) {
        throw 'libXray source commit mismatch.'
    }
    Push-Location $source
    try {
        & $go mod download
        if ($LASTEXITCODE -ne 0) { throw 'libXray dependency restore failed.' }
        & $go mod verify
        if ($LASTEXITCODE -ne 0) { throw 'libXray dependency verification failed.' }
        $mobile = (& $go list -m -f '{{.Version}}' golang.org/x/mobile | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $mobile -ne $native.mobileVersion) {
            throw 'Unexpected x/mobile dependency version.'
        }
        # The mobile binding tools are built from the same locked module.
        & $go build -mod=readonly -trimpath -o (Join-Path $toolBin 'gomobile.exe') golang.org/x/mobile/cmd/gomobile
        if ($LASTEXITCODE -ne 0) { throw 'Could not build gomobile.' }
        & $go build -mod=readonly -trimpath -o (Join-Path $toolBin 'gobind.exe') golang.org/x/mobile/cmd/gobind
        if ($LASTEXITCODE -ne 0) { throw 'Could not build gobind.' }
        [xml]$props = Get-Content -LiteralPath (Join-Path $repositoryRoot 'Directory.Build.props') -Raw
        $minimumApi = [int]($props.Project.PropertyGroup.AndroidMinimumApiLevel | Where-Object { $_ } | Select-Object -First 1)
        # Match upstream AndroidBuilder's linker flags, with a single target
        # and our API minimum (API 27 cannot load Android RELR relocations).
        $linker = '-Wl,-z,max-page-size=16384'
        if ($minimumApi -ge 28) { $linker += ',--pack-dyn-relocs=relr,--use-android-relr-tags' }
        elseif ($minimumApi -ge 23) { $linker += ',--pack-dyn-relocs=android' }
        $env:GOFLAGS = '-mod=readonly'
        New-Item -ItemType Directory -Force -Path (Join-Path $variables.GOPATH 'pkg/gomobile') | Out-Null
        # gomobile locates gobind and javac on PATH; no unpinned gomobile init/install.
        & (Join-Path $toolBin 'gomobile.exe') bind -target android/arm -androidapi $minimumApi -trimpath "-ldflags=-checklinkname=0 -s -w -buildid= -extldflags=$linker" -o $aar .
        if ($LASTEXITCODE -ne 0) { throw 'ARM32 libXray build failed.' }
        if (-not (Test-Path -LiteralPath $aar)) { throw 'ARM32 libXray AAR missing.' }
        if (& git status --porcelain --untracked-files=no) { throw 'Pinned libXray source changed during build.' }
    } finally { Pop-Location }

    # Reject an archive that accidentally includes the wrong JNI architecture.
    $zip = [IO.Compression.ZipFile]::OpenRead($aar)
    try {
        $jni = @($zip.Entries | Where-Object { $_.FullName -match '^jni/[^/]+/[^/]+\.so$' })
        if ($jni.Count -eq 0 -or -not $zip.GetEntry('classes.jar') -or -not $zip.GetEntry('jni/armeabi-v7a/libgojni.so')) {
            throw 'ARM32 AAR lacks Java bindings or JNI library.'
        }
        foreach ($entry in $jni) {
            if (-not $entry.FullName.StartsWith('jni/armeabi-v7a/')) { throw "Unexpected JNI ABI: $($entry.FullName)" }
            $reader = [IO.BinaryReader]::new($entry.Open())
            try {
                $header = $reader.ReadBytes(20)
                if ($header.Length -ne 20 -or $header[0] -ne 0x7f -or $header[1] -ne 69 -or $header[2] -ne 76 -or $header[3] -ne 70 -or
                    $header[4] -ne 1 -or $header[5] -ne 1 -or $header[18] -ne 40 -or $header[19] -ne 0) {
                    throw "Not an ELF32 ARM library: $($entry.FullName)"
                }
            } finally { $reader.Dispose() }
        }
    } finally { $zip.Dispose() }

    $destination = [IO.Path]::GetFullPath($OutputAar)
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
    Copy-Item -LiteralPath $aar -Destination $destination -Force
    $digest = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath "$destination.sha256" -Value "$digest  $([IO.Path]::GetFileName($destination))" -Encoding ascii
    Write-Output "ARM32 libXray AAR: $destination ($digest)"
} finally {
    foreach ($name in $previous.Keys) { [Environment]::SetEnvironmentVariable($name, $previous[$name]) }
    Remove-Item -LiteralPath $temporary -Recurse -Force -ErrorAction SilentlyContinue
}
