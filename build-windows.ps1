[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string] $Runtime,
    [ValidateRange(0, 2147483647)]
    [int] $Beta = 0,
    [string] $Stage,
    [string] $DotNet = 'dotnet',
    # Compatibility with existing build commands. All packages use installed runtimes.
    [switch] $FrameworkDependent
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$project = Join-Path $root 'Sources/Search/Search.Windows.csproj'
$build = Join-Path $root 'build/windows'
$version = (Get-Content -Raw -LiteralPath (Join-Path $root 'VERSION')).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid VERSION' }
if ($Stage -and !$Runtime) { throw 'Staging requires a runtime' }
$release = if ($Beta) { "$version-beta$Beta" } else { $version }
$payload = Join-Path $build 'installer/current'

# The solution build runs analyzers in CI. Avoid repeating that work in each
# publish. Still compile Release with warnings as errors and no smoke fixtures.
$options = @(
    "-p:Version=$release", '-p:Configuration=Release', '-p:SelfContained=false',
    '-p:DebugType=portable', "-p:PathMap=$root=/_/src", '-p:RunAnalyzersDuringBuild=false',
    '-p:IncludeSmokeTests=false', '-p:WebView2NeverCopyLoaderDllToOutputDirectory=true',
    '-p:PublishReferencesDocumentationFiles=false'
)
if ($Runtime) {
    $runtimes = @($Runtime)
    & $DotNet publish $project -r $Runtime -o (Join-Path $payload $Runtime) @options
} else {
    $runtimes = @('win-x64', 'win-arm64')
    # Framework-dependent packages only need app hosts, not the runtime packs.
    & $DotNet msbuild $project -restore -m -t:PublishSearch -p:SearchPackages=true -p:EnableRuntimePackDownload=false @options
}
if ($LASTEXITCODE) { throw "Publish failed ($LASTEXITCODE)" }

$readme = [IO.File]::ReadAllText((Join-Path $root 'README.md'))
$readme = $readme.Replace('(.github/screenshot-windows.png)', '(https://raw.githubusercontent.com/amichyrpi/Search/next/.github/screenshot-windows.png)')
$readme = $readme.Replace('(WINDOWS-PARITY.md)', '(https://github.com/amichyrpi/Search/blob/next/WINDOWS-PARITY.md)')

# Keep this allowlist in sync with DesktopUpdate.Files. Check the manifest
# and the actual directory before giving either to an archive or installer.
$files = @(
    'Search.exe', 'Search.dll', 'Search.Core.dll', 'Search.deps.json', 'Search.runtimeconfig.json',
    'WebView2Loader.dll', 'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.Wpf.dll',
    'Microsoft.Web.WebView2.WinForms.dll', 'Microsoft.Windows.SDK.NET.dll', 'WinRT.Runtime.dll'
)
foreach ($rid in $runtimes) {
    $folder = Join-Path $payload $rid
    $deps = Get-Content -Raw -LiteralPath (Join-Path $folder 'Search.deps.json') | ConvertFrom-Json
    $target = $deps.targets.($deps.runtimeTarget.name)
    if (!$deps.runtimeTarget.name.EndsWith("/$rid") -or !$target."Search/$release") {
        throw "Unexpected publish version or architecture for $rid"
    }
    $assets = foreach ($library in $target.PSObject.Properties.Value) {
        foreach ($kind in 'runtime', 'native') {
            if ($library.$kind) {
                foreach ($name in $library.$kind.PSObject.Properties.Name) { [IO.Path]::GetFileName($name) }
            }
        }
    }
    if (Compare-Object ($files -like '*.dll') $assets) { throw "Unexpected publish dependencies for $rid" }

    $symbols = Join-Path $build "symbols/$rid"
    New-Item -ItemType Directory -Force -Path $symbols | Out-Null
    foreach ($file in 'Search.pdb', 'Search.Core.pdb') {
        Move-Item -LiteralPath (Join-Path $folder $file) -Destination $symbols -Force
    }
    Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $folder -Force
    [IO.File]::WriteAllText((Join-Path $folder 'README.md'), $readme)
    $contents = Get-ChildItem -LiteralPath $folder -Force
    if (($contents | Where-Object PSIsContainer) -or
        (Compare-Object ($files + @('LICENSE', 'README.md')) $contents.Name -CaseSensitive)) {
        throw "Unexpected files in $folder. Use an empty staging directory."
    }
    if ($Stage) {
        New-Item -ItemType Directory -Path $Stage | Out-Null
        Copy-Item -LiteralPath $contents.FullName -Destination $Stage
        return
    }
}

& (Join-Path $root 'Installer/build.ps1') -Version $version -Beta $Beta -Runtime $Runtime
