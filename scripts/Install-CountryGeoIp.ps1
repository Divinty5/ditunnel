[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$manifest = Get-Content -LiteralPath (Join-Path $repo 'eng/country-geoip-version.json') -Raw | ConvertFrom-Json
if ($manifest.version -notmatch '^\d{12}$' -or $manifest.sha256 -notmatch '^[a-f0-9]{64}$') { throw 'Invalid GeoIP manifest.' }
$destination = Join-Path $repo ".tools/country-geoip/$($manifest.version)/geoip.dat"
if ((Test-Path -LiteralPath $destination) -and (Get-FileHash -LiteralPath $destination).Hash -eq $manifest.sha256) { return }
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destination) | Out-Null
$temporary = "$destination.$([Guid]::NewGuid().ToString('N')).download"
try {
    Invoke-WebRequest -Uri $manifest.url -OutFile $temporary
    if ((Get-FileHash -LiteralPath $temporary).Hash -ne $manifest.sha256) { throw 'GeoIP SHA-256 mismatch.' }
    Move-Item -LiteralPath $temporary -Destination $destination -Force
}
finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary } }
