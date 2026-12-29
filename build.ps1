# Build a framework-dependent, unpackaged Windows x64 release.
# Usage: pwsh -File .\build.ps1 [-OutputDir <artifact parent directory>]
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()]
    [string] $OutputDir = (Join-Path $PSScriptRoot 'artifacts')
)

$ErrorActionPreference = 'Stop'
$root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
$appDir = Join-Path $PSScriptRoot 'src\FluentDiff'
$project = Join-Path $appDir 'FluentDiff.csproj'
$version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+(-[A-Za-z0-9.-]+)?$') { throw 'Invalid application version.' }
$name = "FluentDiff-$version-win-x64"
$id = [guid]::NewGuid().ToString('N')
$stage = Join-Path $root ".staging-$id"
$release = Join-Path $root $name
$zip = "$release.zip"

Push-Location -LiteralPath $PSScriptRoot
try {
    $flags = @('-p:DebugType=None', '-p:DebugSymbols=false',
        '-p:CopyOutputSymbolsToPublishDirectory=false', "-p:PathMap=$PSScriptRoot=/_/src")

    dotnet restore .\FluentDiff.slnx -p:Configuration=Release
    if ($LASTEXITCODE -ne 0) { throw 'NuGet restore failed.' }
    dotnet build .\FluentDiff.slnx -c Release --no-restore @flags
    if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }
    dotnet run --project .\tests\FluentDiff.Tests\FluentDiff.Tests.csproj -c Release --no-build --no-restore
    if ($LASTEXITCODE -ne 0) { throw 'FluentDiff tests failed.' }

    # A fresh publish directory keeps stale files out of the portable ZIP.
    dotnet publish .\src\FluentDiff.Cli\FluentDiff.Cli.csproj -c Release -r win-x64 --self-contained false --no-build --no-restore -o $stage @flags
    if ($LASTEXITCODE -ne 0) { throw 'CLI publish failed.' }
    dotnet publish $project -c Release -r win-x64 --self-contained false --no-build --no-restore -o $stage @flags
    if ($LASTEXITCODE -ne 0) { throw 'WinUI publish failed.' }

    $required = @('FluentDiff.exe', 'FluentDiff.dll', 'FluentDiff.Core.dll', 'FluentDiff.Engineering.dll', 'FluentDiff.deps.json',
        'FluentDiff.Cli.exe', 'FluentDiff.Cli.dll', 'FluentDiff.Cli.runtimeconfig.json', 'FluentDiff.Cli.deps.json',
        'FluentDiff.runtimeconfig.json', 'FluentDiff.pri', 'App.xbf', 'MainWindow.xbf', 'CompareView.xbf',
        'Assets\Logo.png', 'Assets\FluentDiff.ico', 'Samples\Images\Board-A.png', 'Samples\Images\Board-B.png')
    foreach ($ver in 'v1.8','v1.9') {
        foreach ($sample in 'Sensors.xlsx','Channels.csv','Firmware.zip','Device.json','Board.xml') {
            $required += "Samples\Documents\$ver\$sample"
        }
    }
    foreach ($file in $required) {
        $path = Join-Path $stage $file
        if (!(Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -eq 0) {
            throw "Missing or empty release file: $file"
        }
    }
    foreach ($folder in 'Assets', 'Samples') {
        $sources = @(Get-ChildItem -LiteralPath (Join-Path $appDir $folder) -File -Recurse -Force)
        if (!$sources.Count) { throw "No source files found in $folder." }
        foreach ($source in $sources) {
            $relative = $source.FullName.Substring($appDir.Length + 1)
            $published = Join-Path $stage $relative
            if (!(Test-Path -LiteralPath $published -PathType Leaf) -or
                (Get-FileHash -LiteralPath $published).Hash -ne (Get-FileHash -LiteralPath $source.FullName).Hash) {
                throw "Missing or outdated release content: $relative"
            }
        }
    }

    # Normalize ZIP entry order and dates independently of local checkout times.
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $files = [IO.Directory]::GetFiles($stage, '*', [IO.SearchOption]::AllDirectories)
    [Array]::Sort($files, [StringComparer]::Ordinal)
    $archive = [IO.Compression.ZipFile]::Open("$stage.zip", [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in $files) {
            $entryName = $file.Substring($stage.Length + 1).Replace('\', '/')
            $entry = $archive.CreateEntry($entryName, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $source = [IO.File]::OpenRead($file)
            try {
                $target = $entry.Open()
                try { $source.CopyTo($target) } finally { $target.Dispose() }
            } finally { $source.Dispose() }
        }
    } finally { $archive.Dispose() }
    $hash = (Get-FileHash -LiteralPath "$stage.zip" -Algorithm SHA256).Hash
    [IO.File]::WriteAllText("$stage.zip.sha256", "$hash  $name.zip" + [Environment]::NewLine, [Text.Encoding]::ASCII)

    # Keep prior outputs intact, including any user changes to the sample files.
    $previous = "$name.previous-$(Get-Date -Format 'yyyyMMdd-HHmmss')-$($id.Substring(0, 6))"
    foreach ($suffix in '', '.zip', '.zip.sha256') {
        if (Test-Path -LiteralPath "$release$suffix") {
            Rename-Item -LiteralPath "$release$suffix" -NewName "$previous$suffix"
        }
    }
    foreach ($suffix in '', '.zip', '.zip.sha256') {
        Rename-Item -LiteralPath "$stage$suffix" -NewName "$name$suffix"
    }

    Write-Host "Application  $release\FluentDiff.exe"
    Write-Host "Portable ZIP $zip"
    Write-Host "SHA256       $hash"
} finally {
    Pop-Location
}
