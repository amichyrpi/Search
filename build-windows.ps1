[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string] $Runtime,
    [ValidateRange(0, 2147483647)]
    [int] $Beta = 0,
    [string] $Stage,
    [string] $DotNet = 'dotnet',
    # Compatibility with existing build commands. All packages now use installed runtimes.
    [switch] $FrameworkDependent
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'Sources/Search/Search.Windows.csproj'
$version = (Get-Content -Raw -LiteralPath (Join-Path $root 'VERSION')).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid VERSION' }
if (-not $Runtime) {
    if ($Stage) { throw 'Staging requires a runtime' }
    & (Join-Path $root 'Installer/build.ps1') -Version $version -Beta $Beta -DotNet $DotNet
    return
}
if ($Beta) { $version += "-beta$Beta" }
# Keep the lightweight publish separate from old self-contained outputs.
$output = Join-Path $root "build/windows/publish/$version/$Runtime-desktop"
$zip = Join-Path $root "build/windows/Search-$version-$Runtime.zip"

# A RID-specific publish already puts WebView2Loader.dll beside Search.exe.
# Disable the WebView2 SDK's extra copy under runtimes/ for AnyCPU builds.
& $DotNet publish $project -c Release -r $Runtime --self-contained false "-p:Version=$version" -p:DebugType=None -p:IncludeSmokeTests=false -o $output `
    -p:WebView2NeverCopyLoaderDllToOutputDirectory=true -p:PublishReferencesDocumentationFiles=false
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $output
# Keep setup instructions offline and link the two larger repository assets.
$readme = [IO.File]::ReadAllText((Join-Path $root 'README.md'))
$readme = $readme.Replace('(.github/screenshot-windows.png)', '(https://raw.githubusercontent.com/amichyrpi/Search/next/.github/screenshot-windows.png)')
$readme = $readme.Replace('(WINDOWS-PARITY.md)', '(https://github.com/amichyrpi/Search/blob/next/WINDOWS-PARITY.md)')
[IO.File]::WriteAllText((Join-Path $output 'README.md'), $readme)

# Use the publish manifest so stale files from older builds cannot leak into
# a release. Search.Core.dll already embeds the complete public suffix list.
$deps = Get-Content -Raw -LiteralPath (Join-Path $output 'Search.deps.json') | ConvertFrom-Json
$target = $deps.targets.($deps.runtimeTarget.name)
$files = @('Search.exe', 'Search.deps.json', 'Search.runtimeconfig.json',
           'LICENSE', 'README.md')
foreach ($library in $target.PSObject.Properties.Value) {
    foreach ($asset in 'runtime', 'native') {
        if ($library.$asset) {
            # RID-specific assemblies and native assets publish at the root.
            $files += $library.$asset.PSObject.Properties.Name | ForEach-Object { [IO.Path]::GetFileName($_) }
        }
    }
}

if ($Stage) {
    # Give the installer only the current publish manifest, even after incremental builds.
    New-Item -ItemType Directory -Path $Stage | Out-Null
    foreach ($file in ($files | Sort-Object -Unique)) {
        Copy-Item -LiteralPath (Join-Path $output $file) -Destination $Stage
    }
    return
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
# PowerShell 7.2+ supports maximum Deflate compression. Windows PowerShell
# 5.1 supports Optimal and creates the same Explorer-compatible ZIP format.
$level = [System.IO.Compression.CompressionLevel]::Optimal
if ([enum]::GetNames($level.GetType()) -contains 'SmallestSize') {
    $level = [System.IO.Compression.CompressionLevel]::SmallestSize
}
$pending = "$zip.$([IO.Path]::GetRandomFileName())"
try {
    $archive = [System.IO.Compression.ZipFile]::Open($pending, 'Create')
    try {
        foreach ($file in ($files | Sort-Object -Unique)) {
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive, (Join-Path $output $file), $file, $level)
        }
    } finally {
        $archive.Dispose()
    }

    $archive = [System.IO.Compression.ZipFile]::OpenRead($pending)
    try {
        $paths = $archive.Entries.FullName -replace '\\', '/'
        foreach ($required in 'Search.exe', 'Search.dll', 'Search.Core.dll', 'WebView2Loader.dll',
                             'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.Wpf.dll',
                             'Microsoft.Web.WebView2.WinForms.dll', 'Microsoft.Windows.SDK.NET.dll',
                             'WinRT.Runtime.dll', 'Search.deps.json', 'Search.runtimeconfig.json',
                             'LICENSE', 'README.md') {
            if ($paths -notcontains $required) { throw "Missing $required in $zip" }
        }
        $bundled = $paths -match '(^|/)(coreclr\.dll|hostfxr\.dll|msedgewebview2\.exe|public_suffix_list\.dat|.*\.(ttf|otf))$'
        if ($bundled) { throw "Unexpected file in $zip ($bundled)" }
        if (@($paths -match '(^|/)WebView2Loader\.dll$').Count -ne 1) { throw "Duplicate WebView2 loader in $zip" }
    } finally {
        $archive.Dispose()
    }
    Move-Item -LiteralPath $pending -Destination $zip -Force
} finally {
    if (Test-Path -LiteralPath $pending) { Remove-Item -LiteralPath $pending }
}
$bytes = (Get-Item -LiteralPath $zip).Length
Write-Host ("{0:N2} MB compressed" -f ($bytes / 1000000))
Write-Output $zip
