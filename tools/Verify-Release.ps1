param([switch]$UpdateManualPackage)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$project = Split-Path $PSScriptRoot -Parent
$outDir = Join-Path $project 'bin/Release/net10.0-windows'
$release = Join-Path $outDir 'WorldLyrics/latest.zip'
$manifest = Get-Content -LiteralPath (Join-Path $outDir 'WorldLyrics.json') -Raw | ConvertFrom-Json
$version = [version]$manifest.AssemblyVersion
$distDir = Join-Path $project 'dist'
$manual = Join-Path $distDir ("WorldLyrics-v{0}.zip" -f $version.ToString(3))
$runtime = @('WorldLyrics.dll', 'WorldLyrics.json', 'WorldLyrics.deps.json', 'LICENSE', 'CsWinRT-LICENSE.txt', 'CsWinRT-NOTICE.txt')

function Assert-Archive([string]$Path, [string]$Prefix, [string[]]$Names) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $expected = @($Names | ForEach-Object { "$Prefix$_" })
        $actual = @($archive.Entries | ForEach-Object FullName)
        if ($actual.Count -ne $expected.Count -or (Compare-Object $expected $actual -CaseSensitive)) {
            throw "Unexpected file list in $Path"
        }
        foreach ($name in $Names) {
            $source = Get-Item -LiteralPath (Join-Path $outDir $name)
            $entry = $archive.GetEntry("$Prefix$name")
            if ($entry.Length -ne $source.Length) { throw "Length mismatch for $name" }
            $stream = $entry.Open()
            try {
                $hash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash
                if ($hash -ne (Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash) {
                    throw "SHA-256 mismatch for $name"
                }
            } finally { $stream.Dispose() }
        }
        Write-Output "PASS  $($Names.Count) files matched by name, length and SHA-256 in $([IO.Path]::GetFileName($Path))"
    } finally { $archive.Dispose() }
}

if ($manifest.InternalName -ne 'WorldLyrics' -or $manifest.DalamudApiLevel -ne 15) { throw 'Unexpected manifest' }
Assert-Archive $release '' ($runtime + 'WorldLyrics.pdb')
if ($UpdateManualPackage) {
    [void][IO.Directory]::CreateDirectory($distDir)
    $temp = Join-Path $distDir ([guid]::NewGuid().ToString() + '.zip')
    try {
        $archive = [IO.Compression.ZipFile]::Open($temp, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($name in $runtime) {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $outDir $name), "WorldLyrics/$name")
            }
        } finally { $archive.Dispose() }
        Assert-Archive $temp 'WorldLyrics/' $runtime
        Move-Item -LiteralPath $temp -Destination $manual -Force
    } finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
}
Assert-Archive $manual 'WorldLyrics/' $runtime

# Both legacy manual-install names carry the release identified by the embedded manifest.
foreach ($aliasName in 'WorldLyrics-v0.1.0.zip', 'WorldLyrics-v0.2.0.zip') {
    $manualInstall = Join-Path $distDir $aliasName
    if ($UpdateManualPackage) {
        $temp = Join-Path $distDir ([guid]::NewGuid().ToString() + '.zip')
        try {
            [IO.File]::Copy($manual, $temp)
            Move-Item -LiteralPath $temp -Destination $manualInstall -Force
        } finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
    }
    Assert-Archive $manualInstall 'WorldLyrics/' $runtime
}
