using System.Diagnostics;
using ChildProcessGuard;

namespace PageAssay;

/// <summary>
/// A browser process this library started, tied to the process that started it: it ends when this object is disposed, and when the
/// owning process goes away without disposing it, killed or crashed.
/// </summary>
internal sealed class OwnedBrowser : IDisposable
{
    // Waits for the end of its input, which the owner holds open and the system closes however the owner ends. Then it ends the
    // browser, if the process with that id still is the browser on this profile (an id can be given to another process), and removes
    // the profile until it stays away: the browser's own children end a moment after it and may still write there. It ignores the
    // signals a terminal sends to the whole group, or it would end before the browser does, and writes nothing: its output goes to
    // the owner, and a write after the owner is gone would end it.
    private const string Watcher = """
        exec >/dev/null 2>&1
        trap '' HUP INT TERM
        while read -r _; do :; done
        if [ -r "/proc/$1/cmdline" ]; then line=$(tr '\0' ' ' < "/proc/$1/cmdline"); else line=$(ps -ww -p "$1" -o command=); fi
        case "$line" in *"$2"*) kill -KILL "$1";; esac
        gone=0
        for _ in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20; do
          if [ -e "$2" ]; then gone=0; rm -rf "$2"; else gone=$((gone + 1)); fi
          [ "$gone" -ge 3 ] && break
          sleep 0.5
        done
        """;

    private readonly BrowserProfile _profile;
    private readonly ProcessGuardian? _guardian;
    private readonly Process? _watcher;
    private bool _disposed;

    public Process Process { get; }

    private OwnedBrowser(Process process, BrowserProfile profile, ProcessGuardian? guardian, Process? watcher)
    {
        Process = process;
        _profile = profile;
        _guardian = guardian;
        _watcher = watcher;
    }

    public static OwnedBrowser Start(ProcessStartInfo start, BrowserProfile profile)
    {
        if (OperatingSystem.IsWindows())
        {
            // A job object: the system ends the browser when the owner's last handle to the job closes.
            var guardian = new ProcessGuardian();
            try
            {
                return new OwnedBrowser(guardian.StartProcessWithStartInfo(start), profile, guardian, watcher: null);
            }
            catch
            {
                guardian.Dispose();
                throw;
            }
        }

        // TODO(upstream): ChildProcessGuard leaves its children running on Linux and macOS when their owner is killed or crashes.
        // Use it here too, and drop the watcher, once it does not.
        var process = Process.Start(start) ?? throw new InvalidOperationException($"The browser at {start.FileName} did not start.");
        try
        {
            return new OwnedBrowser(process, profile, guardian: null, StartWatcher(process.Id, profile.Path));
        }
        catch
        {
            End(process);
            throw;
        }
    }

    private static Process StartWatcher(int browser, string profile)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[]
                 {
                     "-c", Watcher, "page-assay-watcher", browser.ToString(System.Globalization.CultureInfo.InvariantCulture), profile,
                 })
            start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("The watcher that ends the browser with its owner did not start.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        End(Process);
        _guardian?.Dispose();
        if (_watcher is not null) End(_watcher);
        _profile.Dispose();
    }

    private static void End(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
            // It exited between the check and the kill.
        }
        finally
        {
            process.Dispose();
        }
    }
}
