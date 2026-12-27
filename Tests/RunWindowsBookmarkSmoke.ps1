param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$ScratchRoot
)

$ErrorActionPreference = 'Stop'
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
    SEARCH_SMOKE_BOOKMARKS = '1'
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
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processSecurity,
        IntPtr threadSecurity, bool inherit, int flags, IntPtr environment, string workingDirectory,
        ref StartupInfo startup, out ProcessInfo process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int WaitForSingleObject(IntPtr handle, int milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out int exitCode);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    public static int Run(string name, string exe, string profile)
    {
        var desktop = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, 0x00ff, IntPtr.Zero);
        if (desktop == IntPtr.Zero) throw new Win32Exception();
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
                var result = WaitForSingleObject(proc.Process, 150000);
                if (result == 258)
                {
                    using (var running = System.Diagnostics.Process.GetProcessById(proc.ProcessId))
                    {
                        // Process.Kill() also works on Windows PowerShell's .NET Framework.
                        running.Kill();
                        running.WaitForExit();
                    }
                    throw new TimeoutException("Search did not exit within 150 seconds.");
                }
                int code;
                if (result != 0 || !GetExitCodeProcess(proc.Process, out code)) throw new Win32Exception();
                return code;
            }
            finally { CloseHandle(proc.Process); }
        }
        finally { CloseDesktop(desktop); }
    }
}
'@
    }
    $status = [BookmarkSmokeDesktop]::Run($name, $Executable, $profile)
    $resultFile = Join-Path $profile 'smoke-test.txt'
    $result = if (Test-Path -LiteralPath $resultFile) { Get-Content -LiteralPath $resultFile -Raw } else { '' }
    Write-Output $resultFile
    if ($status -ne 0 -or $result -notlike 'PASS *') { throw "Bookmark smoke exited with $status. $result" }
    Write-Output $result
}
finally {
    foreach ($entry in $previousEnvironment.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
    }
}
