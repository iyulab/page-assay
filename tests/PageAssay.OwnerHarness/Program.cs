// A process that owns a browser, for the tests that end it: it starts one, says so, checks the page it was given (if any) and then waits
// to be killed. It never disposes the browser.
using PageAssay;

var browser = await Browser.LaunchAsync();
Console.WriteLine($"ready {browser.WebSocketUrl}");
if (args.Length > 0)
    _ = Assayer.RunAsync(browser, new Uri(args[0]), new AssayOptions());
await Task.Delay(Timeout.InfiniteTimeSpan);
GC.KeepAlive(browser);
