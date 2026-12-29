# Exercise the real setup and removal on a disposable GitHub-hosted Windows runner.
param([Parameter(Mandatory)][string] $Payload)

$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Requires a disposable hosted runner.' }
$arch = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()

$destination = Join-Path $env:RUNNER_TEMP ([IO.Path]::GetRandomFileName())
$installer = Join-Path $PSScriptRoot "../build/windows/SearchInstall-$arch.exe"
$flags = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')
$process = Start-Process -FilePath $installer -WindowStyle Hidden -Wait -PassThru `
    -ArgumentList ($flags + @('/NOICONS', "/DIR=`"$destination`""))
if ($process.ExitCode) { throw "Setup failed ($($process.ExitCode))" }

$uninstaller = Join-Path $destination 'unins000.exe'
try {
    if (Get-ChildItem -LiteralPath $destination -Filter '*.pdb') { throw "Setup installed debug symbols" }
    foreach ($file in Get-ChildItem (Join-Path $Payload "win-$arch") -File) {
        $installed = Join-Path $destination $file.Name
        if ((Get-FileHash $file.FullName).Hash -ne (Get-FileHash $installed).Hash) {
            throw "Incorrect installed file $installed"
        }
    }
} finally {
    $process = Start-Process -FilePath $uninstaller -WindowStyle Hidden -Wait -PassThru -ArgumentList $flags
    if ($process.ExitCode -or (Test-Path (Join-Path $destination 'Search.exe'))) {
        throw 'Search did not uninstall cleanly'
    }
}
