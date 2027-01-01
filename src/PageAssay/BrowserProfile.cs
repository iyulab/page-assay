namespace PageAssay;

/// <summary>
/// A browser profile in the temporary folder. Its owner keeps a file in it open and locked for as long as it lives, so a profile
/// whose lock can be taken belongs to a process that is gone, and the next launch removes it.
/// </summary>
internal sealed class BrowserProfile : IDisposable
{
    internal const string Prefix = "page-assay-";
    private const string LockName = "page-assay.lock";

    // A profile this young may belong to a launch that has made the folder and not locked the file yet.
    private static readonly TimeSpan Settled = TimeSpan.FromMinutes(1);

    private readonly FileStream _lock;

    public string Path { get; }

    private BrowserProfile(string path, FileStream held)
    {
        Path = path;
        _lock = held;
    }

    public static BrowserProfile Create()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return new BrowserProfile(path, Hold(path, FileMode.CreateNew));
    }

    /// <summary>Removes the profiles of processes that ended without removing them. Never throws: one that stays is tried again.</summary>
    public static void RemoveAbandoned(string? folder = null)
    {
        try
        {
            foreach (var path in Directory.EnumerateDirectories(folder ?? System.IO.Path.GetTempPath(), Prefix + "*"))
                RemoveIfAbandoned(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void RemoveIfAbandoned(string path)
    {
        try
        {
            if (!File.Exists(System.IO.Path.Combine(path, LockName))
                || DateTime.UtcNow - Directory.GetCreationTimeUtc(path) < Settled)
                return;
            Hold(path, FileMode.Open).Dispose();
            Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static FileStream Hold(string path, FileMode mode) =>
        new(System.IO.Path.Combine(path, LockName), mode, FileAccess.ReadWrite, FileShare.None);

    /// <summary>Removes the profile. The browser must have ended; its last files may still be let go of for a moment.</summary>
    public void Dispose()
    {
        _lock.Dispose();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
                return;
            }
            catch (IOException) { Thread.Sleep(200); }
            catch (UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }
}
