[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][int] $Beta,
    [Parameter(Mandatory)][string] $DotNet
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$build = Join-Path $root 'build/windows'
$stage = Join-Path $build 'installer'
$payload = Join-Path $stage ([IO.Path]::GetRandomFileName())
$label = if ($Beta) { "$Version beta$Beta" } else { $Version }

# Use the same compiler locally and on the Windows runner.
$tool = Join-Path $build 'tools/innosetup-6.7.3'
$compiler = Join-Path $tool 'tools/ISCC.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    $package = "$tool.zip"
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $tool) | Out-Null
    Invoke-WebRequest -UseBasicParsing -Uri 'https://api.nuget.org/v3-flatcontainer/tools.innosetup/6.7.3/tools.innosetup.6.7.3.nupkg' -OutFile $package
    if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne 'F780898E402FF80612CC8D9FCB8C6E02932BD1CB4C900FFDAA31F9341CFB49F4') {
        throw 'Unexpected Inno Setup package checksum'
    }
    Expand-Archive -LiteralPath $package -DestinationPath $tool -Force
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
foreach ($runtime in 'win-x64', 'win-arm64') {
    $files = Join-Path $payload $runtime
    & (Join-Path $root 'build-windows.ps1') -Runtime $runtime -Beta $Beta -DotNet $DotNet -Stage $files
    if ($LASTEXITCODE) { throw "Publish failed for $runtime" }
    # Installed copies fetch just their architecture, built from the same
    # publish manifest as setup. Never archive a previous publish directory.
    $update = Join-Path $build "Search-$runtime.update"
    [IO.Compression.ZipFile]::CreateFromDirectory($files, "$files.update")
    Move-Item -LiteralPath "$files.update" -Destination $update -Force
}

& $compiler /Qp "/O$build" "/DPayload=$payload" "/DProductVersion=$Version" "/DDisplayVersion=$label" (Join-Path $PSScriptRoot 'Search.iss')
if ($LASTEXITCODE) { throw 'Installer compilation failed' }
$exe = Get-Item -LiteralPath (Join-Path $build 'SearchInstall.exe')
Write-Host ("Search {0} ({1:N2} MB)" -f $label, ($exe.Length / 1000000))
Write-Output $exe.FullName
