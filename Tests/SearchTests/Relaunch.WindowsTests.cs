using System.ComponentModel;

namespace Search.Windows;

internal static partial class SmokeTest
{
    // Exercise the post-shutdown path with a stand-in for package activation.
    private static void CheckPackageRelaunch()
    {
        const string target = @"shell:AppsFolder\Search.Test_abcdefghijklm!App";
        foreach (var (failures, code, attempts, success) in new[]
            { (0, 0, 1, true), (2, 2, 3, true), (10, 170, 5, false), (1, 1223, 1, false), (1, 5, 1, false) })
        {
            int released = 0, opened = 0, waits = 0;
            var result = App.RestartPackage(target, () => released++, command =>
            {
                Check(released == 1 && opened == waits, "Release the old instance before activating the package.");
                Check(command.FileName == target && command.Arguments == "" && command.ArgumentList.Count == 0 &&
                    command.UseShellExecute, "The package identity must be the entire activation target.");
                if (++opened <= failures) throw new Win32Exception(code);
            }, delay =>
            {
                Check(delay > TimeSpan.Zero && ++waits == opened, "Pause only between activation attempts.");
            });
            Check(result == success && opened == attempts && waits == attempts - 1 && released == 1,
                "Only transient package activation errors warrant a bounded retry.");
        }

        foreach (var invalid in new[] { "https://example.test/", @"C:\Search.exe", target + " --arguments",
            target + @"\child", target + "!App", target + "\" & other" })
        {
            var touched = false;
            Check(!App.RestartPackage(invalid, () => touched = true, _ => touched = true, _ => touched = true) && !touched,
                "An invalid package identity must not trigger activation or release the instance.");
        }
    }
}
