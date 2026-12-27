[CmdletBinding()]
param([Parameter(Mandatory)][string] $App)

$ErrorActionPreference = 'Stop'
$appPath = (Resolve-Path -LiteralPath $App).Path
$data = Join-Path $env:TEMP ('search-recovery-' + [Guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $data) { throw 'Expected a new disposable data folder.' }
$ready = Join-Path $data 'recovery.pid'
$report = Join-Path $data 'smoke-test.txt'
$previous = $env:SEARCH_SMOKE_BROWSER_RECOVERY
try {
    $env:SEARCH_SMOKE_BROWSER_RECOVERY = '1'
    $child = Start-Process -FilePath $appPath -ArgumentList @('--smoke-test', '--data-dir', ('"' + $data + '"')) `
        -WorkingDirectory (Split-Path -Parent $appPath) -WindowStyle Hidden -PassThru
} finally {
    $env:SEARCH_SMOKE_BROWSER_RECOVERY = $previous
}

try {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $ready) -and !$child.HasExited) {
        if ($timer.Elapsed.TotalSeconds -gt 55) { throw "Browser setup timed out in $data" }
        Start-Sleep -Milliseconds 150
    }
    if (!$child.HasExited) {
        $browserId = [int](Get-Content -LiteralPath $ready -Raw)
        $browser = Get-Process -Id $browserId
        # Hold a handle while checking ownership so a recycled PID cannot be targeted.
        $null = $browser.Handle
        $info = Get-CimInstance Win32_Process -Filter "ProcessId=$browserId"
        $folder = Join-Path $data 'WebView2'
        if ($child.HasExited -or $browser.HasExited -or $browser.StartTime -lt $child.StartTime -or
            $info.Name -ne 'msedgewebview2.exe' -or $info.ParentProcessId -ne $child.Id -or
            $info.CommandLine.Replace('/', '\').IndexOf($folder, [StringComparison]::OrdinalIgnoreCase) -lt 0) {
            throw "Could not verify ownership of disposable WebView2 process for $data"
        }
        $browser.Kill()
        if (!$child.WaitForExit(55000)) { throw "Recovery timed out in $data" }
    }
    $result = Get-Content -LiteralPath $report -Raw
    if ($child.ExitCode -ne 0 -or $result -notlike 'PASS WebView2 process replacement*') {
        throw "Recovery failed in $data. $result"
    }
    Write-Output $result
} finally {
    if (!$child.HasExited) { $child.Kill() }
}
