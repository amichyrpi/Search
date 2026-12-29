[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][int] $Beta,
    [ValidateSet('win-x64', 'win-arm64', '')][string] $Runtime
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$build = Join-Path $root 'build/windows'
$payload = Join-Path $build 'installer/current'
$release = if ($Beta) { "$Version-beta$Beta" } else { $Version }
$label = if ($Beta) { "$Version beta$Beta" } else { $Version }
$runtimes = if ($Runtime) { $Runtime } else { 'win-x64', 'win-arm64' }

function Get-SetupCompiler {
    $tool = Join-Path $build 'tools/innosetup-6.7.3'
    $compiler = Join-Path $tool 'tools/ISCC.exe'
    if (!(Test-Path -LiteralPath $compiler)) {
        $package = "$tool.zip"
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $tool) | Out-Null
        Invoke-WebRequest -UseBasicParsing -Uri 'https://api.nuget.org/v3-flatcontainer/tools.innosetup/6.7.3/tools.innosetup.6.7.3.nupkg' -OutFile $package
        if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne 'F780898E402FF80612CC8D9FCB8C6E02932BD1CB4C900FFDAA31F9341CFB49F4') {
            throw 'Unexpected Inno Setup package checksum'
        }
        Expand-Archive -LiteralPath $package -DestinationPath $tool -Force
    }
    return $compiler
}

# Reuse a full release only when every input AND every final file still
# matches. A single-architecture build can replace just one of these ZIPs.
$outputs = @()
$inputs = @($PSCommandPath, "$root/build-windows.ps1", "$PSScriptRoot/Search.iss", "$root/Icon/Search.ico")
foreach ($rid in $runtimes) {
    $outputs += "Search-$release-$rid.zip", "Search-$release-$rid-PDB.zip"
    $inputs += (Get-ChildItem -LiteralPath "$payload/$rid" -File | Sort-Object Name).FullName
    $inputs += "$build/symbols/$rid/Search.pdb", "$build/symbols/$rid/Search.Core.pdb"
}
if (!$Runtime) {
    # Retire the previous build's combined installer even on a cache hit.
    $legacy = Join-Path $build 'SearchInstall.exe'
    if (Test-Path -LiteralPath $legacy -PathType Leaf) { Remove-Item -LiteralPath $legacy -Force }
    $outputs += 'SearchInstall-x64.exe', 'SearchInstall-arm64.exe',
                'Search-win-x64.update', 'Search-win-arm64.update'
}
$paths = $outputs | ForEach-Object { Join-Path $build $_ }
$stamp = Join-Path $payload "package$Runtime.sha256"
$inputHashes = $null
if ((Test-Path -LiteralPath $stamp) -and !($paths | Where-Object { !(Test-Path -LiteralPath $_ -PathType Leaf) })) {
    $inputHashes = (Get-FileHash -LiteralPath $inputs).Hash -join ''
    $fingerprint = $inputHashes + ((Get-FileHash -LiteralPath $paths).Hash -join '')
    if ([IO.File]::ReadAllText($stamp) -eq $fingerprint) {
        Write-Host "Search $release packages are up to date."
        return $paths
    }
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$pending = Join-Path $build "installer/$([IO.Path]::GetRandomFileName())"
New-Item -ItemType Directory -Path $pending | Out-Null
$jobs = @{}
$archives = @()
try {
    if (!$Runtime) {
        # Overlap both installers with ZIP compression.
        $compiler = Get-SetupCompiler
        foreach ($arch in 'x64', 'arm64') {
            $arguments = @('/Q', "/O$pending", "/DPayload=$payload", "/DProductVersion=$Version",
                           "/DDisplayVersion=$label", "/DTargetArch=$arch", "$PSScriptRoot\Search.iss")
            $quoted = $arguments | ForEach-Object { '"' + $_ + '"' }
            $jobs[$arch] = Start-Process -FilePath $compiler -ArgumentList $quoted -PassThru -WindowStyle Hidden -RedirectStandardError "$pending/$arch.log"
        }
    }

    # Compress both app directories concurrently, including in PowerShell 5.1.
    # Use absolute paths because worker runspaces have their own location.
    foreach ($rid in $runtimes) {
        $zip = Join-Path $pending "Search-$release-$rid.zip"
        $worker = [PowerShell]::Create()
        [void]$worker.AddScript({
            param($folder, $destination)
            [IO.Compression.ZipFile]::CreateFromDirectory($folder, $destination)
        }).AddArgument("$payload/$rid").AddArgument($zip)
        $archives += @{ Worker = $worker; Task = $worker.BeginInvoke(); Path = $zip; Runtime = $rid }
        $symbols = [IO.Compression.ZipFile]::Open("$pending/Search-$release-$rid-PDB.zip", 'Create')
        try {
            foreach ($name in 'Search.pdb', 'Search.Core.pdb') {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($symbols, "$build/symbols/$rid/$name", $name)
            }
        } finally {
            $symbols.Dispose()
        }
    }

    # On a cold build, overlap hashing with compression.
    if (!$inputHashes) { $inputHashes = (Get-FileHash -LiteralPath $inputs).Hash -join '' }
    foreach ($archive in $archives) {
        [void]$archive.Worker.EndInvoke($archive.Task)
        if ($archive.Worker.HadErrors) { throw $archive.Worker.Streams.Error[0] }
        if (!$Runtime) {
            # The updater accepts exactly the same files at the ZIP root.
            Copy-Item -LiteralPath $archive.Path -Destination "$pending/Search-$($archive.Runtime).update"
        }
    }
    foreach ($arch in $jobs.Keys) {
        $jobs[$arch].WaitForExit()
        if ($jobs[$arch].ExitCode) { throw "Setup failed for $arch. $(Get-Content -Raw -LiteralPath "$pending/$arch.log")" }
    }
    foreach ($name in $outputs) {
        if (!(Test-Path -LiteralPath "$pending/$name" -PathType Leaf)) { throw "Missing $name" }
    }
    foreach ($name in $outputs) {
        Move-Item -LiteralPath "$pending/$name" -Destination $build -Force
    }
    [IO.File]::WriteAllText($stamp, $inputHashes + ((Get-FileHash -LiteralPath $paths).Hash -join ''))
    Write-Output $paths
} finally {
    foreach ($archive in $archives) { $archive.Worker.Dispose() }
    foreach ($process in $jobs.Values) {
        $process.WaitForExit()
        $process.Dispose()
    }
    Get-ChildItem -LiteralPath $pending -File | Remove-Item -Force
    Remove-Item -LiteralPath $pending
}
