using System.Diagnostics;
using System.Net.Sockets;

namespace PageAssay.Tests;

/// <summary>A browser this library starts ends with the process that started it, however that process ends.</summary>
public sealed class OwnerTests
{
    private const string BusyPage = "<!doctype html><title>busy</title><p>x</p><script>setTimeout(() => { while (true) {} }, 300)</script>";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_browser_ends_and_its_profile_goes_when_its_owner_is_killed(bool onABusyPage)
    {
        Assert.SkipWhen(Browser.FindExecutable() is null, "No browser is installed.");
        var temp = Directory.CreateTempSubdirectory("owner-test-");
        using var site = new TestSite();
        try
        {
            using var owner = StartOwner(temp.FullName, onABusyPage ? site.Page("busy.html", BusyPage).AbsoluteUri : null);
            var line = await owner.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(40));
            Assert.StartsWith("ready ws://", line);
            var endpoint = new Uri(line!["ready ".Length..]);
            if (onABusyPage) await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.True(await AnswersAsync(endpoint), "The browser should run while its owner does.");

            owner.Kill(); // the owner alone: a tree kill would end the browser by itself
            await owner.WaitForExitAsync();

            Assert.True(await UntilAsync(async () => !await AnswersAsync(endpoint)), "The browser was still there after its owner was killed.");
            // On Windows the system ends the browser and nothing is left to remove the folder; the next launch does.
            if (!OperatingSystem.IsWindows())
                Assert.True(await UntilAsync(() => Task.FromResult(Profiles(temp.FullName).Length == 0)),
                    $"The profile was left behind: {string.Join(", ", Left(temp.FullName))}");
        }
        finally
        {
            try { temp.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void Only_a_profile_nobody_holds_is_removed()
    {
        var temp = Directory.CreateTempSubdirectory("profiles-test-");
        try
        {
            string Make(string name, DateTime created, bool withLock = true)
            {
                var path = Directory.CreateDirectory(Path.Combine(temp.FullName, name)).FullName;
                if (withLock) File.WriteAllText(Path.Combine(path, "page-assay.lock"), "");
                Directory.SetCreationTimeUtc(path, created);
                return path;
            }

            var old = DateTime.UtcNow.AddHours(-1);
            var abandoned = Make("page-assay-abandoned", old);
            var held = Make("page-assay-held", old);
            var starting = Make("page-assay-starting", DateTime.UtcNow);
            var unknown = Make("page-assay-unknown", old, withLock: false);
            var foreign = Make("other", old);

            using (new FileStream(Path.Combine(held, "page-assay.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                BrowserProfile.RemoveAbandoned(temp.FullName);

            Assert.False(Directory.Exists(abandoned));
            Assert.All([held, starting, unknown, foreign], path => Assert.True(Directory.Exists(path), path));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static Process StartOwner(string temp, string? page)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "PageAssay.OwnerHarness.dll"));
        if (page is not null) start.ArgumentList.Add(page);
        foreach (var name in new[] { "TMPDIR", "TMP", "TEMP" }) start.Environment[name] = temp;
        return Process.Start(start)!;
    }

    private static IEnumerable<string> Left(string temp) =>
        Profiles(temp).SelectMany(p => Directory.EnumerateFileSystemEntries(p, "*", SearchOption.AllDirectories)).Take(20);

    private static string[] Profiles(string temp) => Directory.GetDirectories(temp, "page-assay-*");

    private static async Task<bool> AnswersAsync(Uri endpoint)
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(endpoint.Host, endpoint.Port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static async Task<bool> UntilAsync(Func<Task<bool>> isTrue)
    {
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(15); await Task.Delay(200))
            if (await isTrue()) return true;
        return false;
    }
}
