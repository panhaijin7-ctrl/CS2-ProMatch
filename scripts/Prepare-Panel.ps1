[CmdletBinding()]
param([string]$Archive)

$ErrorActionPreference = 'Stop'
$commit = '055df1b617cf1aa5ff45911bcff9fd05ab2f48aa'
$root = Split-Path -Parent $PSScriptRoot
$panel = Join-Path $root 'Panel'
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'panel-inputs.json') -Raw -Encoding UTF8 | ConvertFrom-Json

if (-not $Archive) {
    $cache = Join-Path $root '.cache'
    $Archive = Join-Path $cache "$commit.zip"
    if (-not (Test-Path -LiteralPath $Archive -PathType Leaf)) {
        [void][IO.Directory]::CreateDirectory($cache)
        $tmp = Join-Path $cache ([Guid]::NewGuid().ToString() + '.part')
        Invoke-WebRequest -UseBasicParsing -Uri "https://codeload.github.com/numakkiyu/Local-Arena/zip/$commit" -OutFile $tmp
        [IO.File]::Move($tmp,$Archive)
    }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$archivePath = (Resolve-Path -LiteralPath $Archive).Path
$zip = [IO.Compression.ZipFile]::OpenRead($archivePath)
$checked = 0
$pending = @()
try {
    foreach ($row in $manifest.PSObject.Properties) {
        $name = $row.Name
        if ($name -notmatch '^(public/team-logos/[\w.-]+\.png|src/data/\w+\.json)$') {
            throw "Unexpected input $name"
        }
        $dest = Join-Path $panel $name
        if (Test-Path -LiteralPath $dest) {
            if ((Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash -ne $row.Value) {
                throw "Local file differs. Refusing to overwrite $name"
            }
        } else {
            $match = @($zip.Entries | Where-Object { $_.FullName.EndsWith("/Panel/$name", [StringComparison]::Ordinal) })
            if ($match.Count -ne 1 -or $match[0].Length -gt 10MB) { throw "Unexpected archive entry for $name" }
            $stream = $match[0].Open()
            $hash = [Security.Cryptography.SHA256]::Create()
            try { $sum = [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '') }
            finally { $hash.Dispose(); $stream.Dispose() }
            if ($sum -ne $row.Value) { throw "Archive checksum mismatch for $name" }
            $pending += [PSCustomObject]@{Entry=$match[0]; Destination=$dest}
        }
        $checked++
    }
    foreach ($item in $pending) {
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($item.Destination))
        [IO.Compression.ZipFileExtensions]::ExtractToFile($item.Entry, $item.Destination, $false)
    }
} finally { $zip.Dispose() }
Write-Output "Verified $checked upstream inputs. Restored $($pending.Count) files."
