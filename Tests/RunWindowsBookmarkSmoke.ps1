# -NativeDrag temporarily switches the interactive session to the disposable desktop.
param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$ScratchRoot,
    [switch]$NativeDrag,
    [ValidateSet('Bookmarks','Downloads','TabDrag','Library','HomeFocus','AddressCard','Menus')][string]$Suite = 'Bookmarks'
)

$ErrorActionPreference = 'Stop'
if ($NativeDrag -and $Suite -ne 'Bookmarks') { throw '-NativeDrag requires the Bookmarks suite.' }
function Get-VerifiedPath([string]$Path) {
    $item = Get-Item -LiteralPath $Path
    $fullPath = $item.FullName
    if ($fullPath -notmatch '^[D-Z]:\\') { throw "Expected a path off C: $fullPath" }
    while ($null -ne $item) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Reparse points are unsupported: $($item.FullName)"
        }
        $item = if ($item -is [IO.FileInfo]) { $item.Directory } else { $item.Parent }
    }
    return $fullPath
}

$Executable = Get-VerifiedPath $Executable
$ScratchRoot = Get-VerifiedPath $ScratchRoot
$name = 'SearchBookmarkSmoke-' + [Guid]::NewGuid().ToString('N')
$directory = (New-Item -ItemType Directory -Path (Join-Path $ScratchRoot $name)).FullName
$temp = (New-Item -ItemType Directory -Path (Join-Path $directory 'temp')).FullName
$cli = (New-Item -ItemType Directory -Path (Join-Path $directory 'cli')).FullName
$local = (New-Item -ItemType Directory -Path (Join-Path $directory 'local')).FullName
$roaming = (New-Item -ItemType Directory -Path (Join-Path $directory 'roaming')).FullName
$profile = Join-Path $directory 'profile'
$testEnvironment = @{
    TEMP = $temp
    TMP = $temp
    DOTNET_CLI_HOME = $cli
    DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    LOCALAPPDATA = $local
    APPDATA = $roaming
    SEARCH_SMOKE_HOME_FOCUS = if ($Suite -eq 'HomeFocus') { '1' } else { $null }
    SEARCH_SMOKE_SITE_CARD = if ($Suite -eq 'AddressCard') { '1' } else { $null }
    SEARCH_SMOKE_ADDRESS_HISTORY_AND_CARD = if ($Suite -eq 'Menus') { '1' } else { $null }
    SEARCH_SMOKE_LIBRARY = if ($Suite -eq 'Library') { '1' } else { $null }
    SEARCH_SMOKE_BOOKMARKS = if ($Suite -eq 'Bookmarks') { '1' } else { $null }
    SEARCH_SMOKE_DOWNLOADS = if ($Suite -eq 'Downloads') { '1' } else { $null }
    SEARCH_SMOKE_DOWNLOAD_DIALOGS = if ($Suite -eq 'Downloads') { '1' } else { $null }
    SEARCH_SMOKE_TAB_DRAG = if ($Suite -eq 'TabDrag') { '1' } else { $null }
    SEARCH_SMOKE_TAB_DRAG_NATIVE = $null
    SEARCH_SMOKE_BOOKMARK_DRAG = if ($NativeDrag) { $name } else { $null }
}
$previousEnvironment = @{}
try {
    foreach ($entry in $testEnvironment.GetEnumerator()) {
        $previousEnvironment[$entry.Key] = [Environment]::GetEnvironmentVariable($entry.Key)
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
    }
    if (-not ('BookmarkSmokeDesktop' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

public static class BookmarkSmokeDesktop
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string Reserved, Desktop, Title;
        public int X, Y, Width, Height, XChars, YChars, Fill, Flags;
        public short ShowWindow, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr settings, int flags, int access, IntPtr security);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(int flags, bool inherit, int access);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SwitchDesktop(IntPtr desktop);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processSecurity,
        IntPtr threadSecurity, bool inherit, int flags, IntPtr environment, string workingDirectory,
        ref StartupInfo startup, out ProcessInfo process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int WaitForSingleObject(IntPtr handle, int milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out int exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, int exitCode);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    public static int Run(string name, string exe, string profile, bool nativeDrag)
    {
        var desktop = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, nativeDrag ? 0x01ff : 0x00ff, IntPtr.Zero);
        if (desktop == IntPtr.Zero) throw new Win32Exception();
        IntPtr original = IntPtr.Zero;
        var switched = false;
        try
        {
            var start = new StartupInfo { Size = Marshal.SizeOf(typeof(StartupInfo)), Desktop = name };
            var command = new StringBuilder("\"" + exe + "\" --smoke-test --data-dir \"" + profile + "\"");
            ProcessInfo proc;
            if (!CreateProcess(exe, command, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero,
                Path.GetDirectoryName(exe), ref start, out proc)) throw new Win32Exception();
            CloseHandle(proc.Thread);
            try
            {
                if (nativeDrag)
                {
                    var ready = Path.Combine(profile, "native-drag-ready");
                    var startup = Stopwatch.StartNew();
                    while (!File.Exists(ready))
                    {
                        if (WaitForExit(proc.Process, 50)) return ExitCode(proc.Process);
                        if (startup.Elapsed.TotalSeconds >= 120)
                            throw new TimeoutException("The bookmark drag window did not become ready.");
                    }
                    original = OpenInputDesktop(0, false, 0x0100); // DESKTOP_SWITCHDESKTOP
                    if (original == IntPtr.Zero) throw new Win32Exception();
                    if (!SwitchDesktop(desktop)) throw new Win32Exception();
                    switched = true;
                }
                if (!WaitForExit(proc.Process, nativeDrag ? 30000 : 150000))
                    throw new TimeoutException("Search did not finish bookmark smoke.");
                return ExitCode(proc.Process);
            }
            finally
            {
                try
                {
                    if (!WaitForExit(proc.Process, 0) && !TerminateProcess(proc.Process, 1))
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (!WaitForExit(proc.Process, 0)) throw new Win32Exception(error);
                    }
                }
                finally { CloseHandle(proc.Process); }
            }
        }
        finally
        {
            try
            {
                if (switched && !SwitchDesktop(original)) throw new Win32Exception();
            }
            finally
            {
                if (original != IntPtr.Zero) CloseDesktop(original);
                CloseDesktop(desktop);
            }
        }
    }

    private static bool WaitForExit(IntPtr process, int milliseconds)
    {
        var result = WaitForSingleObject(process, milliseconds);
        if (result == 0) return true;
        if (result == 258) return false;
        throw new Win32Exception();
    }

    private static int ExitCode(IntPtr process)
    {
        int code;
        if (!GetExitCodeProcess(process, out code)) throw new Win32Exception();
        return code;
    }
}
'@
    }
    $status = [BookmarkSmokeDesktop]::Run($name, $Executable, $profile, $NativeDrag.IsPresent)
    $resultFile = Join-Path $profile 'smoke-test.txt'
    $result = if (Test-Path -LiteralPath $resultFile) { Get-Content -LiteralPath $resultFile -Raw } else { '' }
    $expected = if ($NativeDrag) { 'PASS native Win32 bookmark drag*' } else { 'PASS *' }
    Write-Output $resultFile
    if ($status -ne 0 -or $result -notlike $expected) { throw "$Suite smoke exited with $status. Expected $expected. $result" }
    Write-Output $result
}
finally {
    foreach ($entry in $previousEnvironment.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
    }
}
