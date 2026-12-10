using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using PageAssay.Cdp;

namespace PageAssay;

public static partial class Assayer
{
    private sealed partial class Run
    {
        private int? _step;
        private int _effects; // requests, dialogs, downloads, windows: what a press can do besides changing the document

        // An action that cannot be done ends the steps: what follows would fail for the same reason. A failed expectation does not.
        private async Task StepsAsync(CancellationToken cancellationToken)
        {
            await Send("Emulation.setFocusEmulationEnabled", new JsonObject { ["enabled"] = true }, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < options.Steps.Count; i++)
            {
                var step = options.Steps[i];
                lock (_gate) _step = i + 1;
                string? expected = null, observed;
                var (action, target) = step switch
                {
                    PressStep s => ("press", s.Target),
                    FillStep s => ("fill", s.Target),
                    ChooseStep s => ("choose", s.Target),
                    EnterStep => ("enter", null),
                    ReloadStep => ("reload", null),
                    ExpectStep s => ("expect", s.Target),
                    _ => throw new InvalidOperationException("Unknown step."),
                };
                var ends = step is not ExpectStep;
                switch (step)
                {
                    case PressStep press:
                        expected = "a control that can be pressed";
                        observed = await PressAsync(press, cancellationToken).ConfigureAwait(false);
                        if (observed is Idle) (expected, ends) = ("the page to respond", false);
                        break;
                    case FillStep fill:
                        expected = $"a field that takes \"{fill.Text}\"";
                        observed = await OnFirstAsync(fill.Target, element => FillAsync(element, fill.Text, cancellationToken), cancellationToken).ConfigureAwait(false);
                        break;
                    case ChooseStep choose:
                        expected = $"the option \"{choose.Option}\"";
                        observed = await OnFirstAsync(choose.Target, async element =>
                            Why(await CallAsync(element, StepScripts.Choose, cancellationToken, choose.Option).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);
                        break;
                    case EnterStep:
                        observed = null;
                        await KeyAsync("Enter", 13, "\r", cancellationToken).ConfigureAwait(false);
                        break;
                    case ReloadStep:
                        expected = "the page to load again";
                        observed = await ReloadAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    default:
                        var expect = (ExpectStep)step;
                        expected = Wanted(expect);
                        observed = await ExpectAsync(expect, cancellationToken).ConfigureAwait(false);
                        break;
                }
                if (step is not ExpectStep) await WaitQuietAsync(options.SettleTimeout, cancellationToken).ConfigureAwait(false);
                if (observed is null) continue;
                var skipped = ends ? options.Steps.Count - i - 1 : 0;
                Add(FindingKinds.Interaction, Fields(("step", i + 1), ("action", action), ("target", target?.ToString()), ("expected", expected),
                    ("observed", observed), ("skipped", skipped > 0 ? skipped : null)), PageAssay.Phase.Use);
                if (ends) return;
            }
        }

        private const string Idle = "nothing changed";

        private async Task<string?> PressAsync(PressStep press, CancellationToken cancellationToken) =>
            await OnFirstAsync(press.Target, async element =>
            {
                var aim = await CallAsync(element, StepScripts.Aim, cancellationToken).ConfigureAwait(false);
                if (Why(aim) is { } why) return why;
                var (x, y) = (aim!.Value.GetProperty("x").GetDouble(), aim.Value.GetProperty("y").GetDouble());
                // A button's own look (pressed, focused) is not an answer, so its picture is taken around it; a checkbox's or a canvas's is.
                var around = aim.Value.TryGetProperty("around", out var box) ? box.EnumerateArray().Select(n => n.GetDouble()).ToArray() : null;
                // The pointer arrives first, so a hover style is not taken for the answer to the press.
                await MouseAsync("mouseMoved", x, y, cancellationToken).ConfigureAwait(false);
                await WaitQuietAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                var picture = press.MaySeemIdle ? null : await PictureAsync(around, cancellationToken).ConfigureAwait(false);
                var effects = Volatile.Read(ref _effects);
                var changes = await ChangesAsync(cancellationToken).ConfigureAwait(false);
                await MouseAsync("mousePressed", x, y, cancellationToken).ConfigureAwait(false);
                await MouseAsync("mouseReleased", x, y, cancellationToken).ConfigureAwait(false);
                if (press.MaySeemIdle) return null;
                var deadline = _clock.ElapsedMilliseconds + (long)options.StepTimeout.TotalMilliseconds;
                var looksChanged = false;
                while (true)
                {
                    if (Volatile.Read(ref _effects) != effects) return null;
                    if (await ChangesAsync(cancellationToken).ConfigureAwait(false) != changes) return null;
                    // A look that lasts only while the button is down is not an answer: the picture has to stay changed until the next one.
                    var differs = await PictureAsync(around, cancellationToken).ConfigureAwait(false) != picture;
                    if (differs && looksChanged) return null;
                    looksChanged = differs;
                    if (_clock.ElapsedMilliseconds >= deadline) return Idle;
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
            }, cancellationToken).ConfigureAwait(false);

        private async Task<string?> FillAsync(string element, string text, CancellationToken cancellationToken)
        {
            var ready = await CallAsync(element, StepScripts.Ready, cancellationToken, text).ConfigureAwait(false);
            if (Why(ready) is { } why) return why;
            if (ready!.Value.GetProperty("how").GetString() != "type") return null;
            if (text.Length > 0)
                await Send("Input.insertText", new JsonObject { ["text"] = text }, cancellationToken).ConfigureAwait(false);
            else
                await KeyAsync("Delete", 46, null, cancellationToken).ConfigureAwait(false);
            return null;
        }

        private async Task KeyAsync(string key, int code, string? text, CancellationToken cancellationToken)
        {
            var down = new JsonObject { ["type"] = text is null ? "rawKeyDown" : "keyDown", ["key"] = key, ["code"] = key, ["windowsVirtualKeyCode"] = code };
            if (text is not null) down["text"] = text;
            await Send("Input.dispatchKeyEvent", down, cancellationToken).ConfigureAwait(false);
            await Send("Input.dispatchKeyEvent", new JsonObject { ["type"] = "keyUp", ["key"] = key, ["code"] = key, ["windowsVirtualKeyCode"] = code },
                cancellationToken).ConfigureAwait(false);
        }

        private async Task<string?> ReloadAsync(CancellationToken cancellationToken)
        {
            lock (_gate) _loadMs = null;
            await Send("Page.reload", null, cancellationToken).ConfigureAwait(false);
            return await WaitAsync(() => _loadMs is not null, options.LoadTimeout, cancellationToken).ConfigureAwait(false) ? null : "it did not finish loading";
        }

        private static string Wanted(ExpectStep expect)
        {
            var how = (expect.EvenHidden ? "in the document" : "shown") + (expect.AnyOf.Count == 0 ? "" : $" holding {Target.Quoted(expect.AnyOf)}");
            return expect.Count switch
            {
                null when expect.AtLeast == 1 => "it to be " + how,
                null => string.Create(CultureInfo.InvariantCulture, $"at least {expect.AtLeast} {how}"),
                0 => "none " + how,
                { } n => string.Create(CultureInfo.InvariantCulture, $"{n} {how}"),
            };
        }

        private async Task<string?> ExpectAsync(ExpectStep expect, CancellationToken cancellationToken)
        {
            var deadline = _clock.ElapsedMilliseconds + (long)options.StepTimeout.TotalMilliseconds;
            while (true)
            {
                var held = new List<string>();
                foreach (var element in await SeenAsync(expect.Target, cancellationToken, expect.EvenHidden).ConfigureAwait(false))
                    if (await CallAsync(element, StepScripts.Held, cancellationToken).ConfigureAwait(false) is { ValueKind: JsonValueKind.String } text)
                        held.Add(text.GetString()!);
                var matching = expect.AnyOf.Count == 0 ? held.Count : held.Count(h => Holds(h, expect.AnyOf));
                if (expect.Count is { } count ? matching == count : matching >= expect.AtLeast) return null;
                if (_clock.ElapsedMilliseconds >= deadline)
                    return held.Count == 0 ? expect.EvenHidden ? "none is there" : "none is shown"
                        : matching > 0 ? string.Create(CultureInfo.InvariantCulture, $"there are {matching}")
                        : $"it holds \"{Short(held[0])}\"";
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }

        private static string Squash(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        // Ignoring case: what a style sheet puts in capitals reads so in the rendered text.
        private static bool Holds(string whole, IEnumerable<string> anyOf) => anyOf.Any(t => whole.Contains(Squash(t), StringComparison.OrdinalIgnoreCase));

        private static string Short(string text) => text.Length <= 120 ? text : string.Concat(text.AsSpan(0, 119), "…");

        // Does something with the first visible match, waiting for one; the answer is why it could not be done, or null.
        private async Task<string?> OnFirstAsync(Target target, Func<string, Task<string?>> act, CancellationToken cancellationToken)
        {
            var deadline = _clock.ElapsedMilliseconds + (long)options.StepTimeout.TotalMilliseconds;
            while (true)
            {
                if ((await SeenAsync(target, cancellationToken).ConfigureAwait(false)).FirstOrDefault() is { } element)
                    return await act(element).ConfigureAwait(false);
                if (_clock.ElapsedMilliseconds >= deadline) return "none is shown";
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }

        // The visible elements a target names (with evenHidden, the others too), in document order, as handles in the isolated world.
        private async Task<List<string>> SeenAsync(Target target, CancellationToken cancellationToken, bool evenHidden = false)
        {
            int? world;
            lock (_gate) world = _worldContext;
            if (world is null) return [];
            var seen = new List<string>();
            try
            {
                await foreach (var handle in HandlesAsync(target, world.Value, cancellationToken).ConfigureAwait(false))
                    if (evenHidden || await CallAsync(handle, StepScripts.IsSeen, cancellationToken).ConfigureAwait(false) is { ValueKind: JsonValueKind.True })
                        seen.Add(handle);
            }
            catch (CdpException) when (!cancellationToken.IsCancellationRequested)
            {
                return []; // the document went away while it was read; the next look finds the new one
            }
            return seen;
        }

        private async IAsyncEnumerable<string> HandlesAsync(Target target, int world,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (target.Selector is { } selector)
            {
                var all = await Send("Runtime.evaluate", new JsonObject
                {
                    ["expression"] = $"[...document.querySelectorAll({JsonSerializer.Serialize(selector)})]", ["contextId"] = world,
                }, cancellationToken).ConfigureAwait(false);
                if (all.TryGetProperty("exceptionDetails", out _)) throw new ArgumentException($"The selector of a step does not parse: {selector}");
                var items = await Send("Runtime.getProperties", new JsonObject
                {
                    ["objectId"] = all.GetProperty("result").GetProperty("objectId").GetString(), ["ownProperties"] = true,
                }, cancellationToken).ConfigureAwait(false);
                foreach (var item in items.GetProperty("result").EnumerateArray())
                {
                    if (!int.TryParse(item.GetProperty("name").GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out _)) continue;
                    var element = item.GetProperty("value").GetProperty("objectId").GetString()!;
                    if (target.NamedAnyOf.Count == 0 || Holds(await NameAsync(element, cancellationToken).ConfigureAwait(false), target.NamedAnyOf))
                        yield return element;
                }
                yield break;
            }
            var tree = await Send("Accessibility.getFullAXTree", null, cancellationToken).ConfigureAwait(false);
            var named = new List<(string Name, int Node)>();
            foreach (var node in tree.GetProperty("nodes").EnumerateArray())
            {
                if (node.GetProperty("ignored").GetBoolean() || !node.TryGetProperty("backendDOMNodeId", out var id)) continue;
                var role = node.TryGetProperty("role", out var r) && r.TryGetProperty("value", out var rv) ? rv.GetString() ?? "" : "";
                // A lookup by name alone is for what a person would call by it — not the runs of text inside, nor the whole page.
                if (target.Role is null ? role is "StaticText" or "InlineTextBox" or "RootWebArea" or "generic" or "none"
                    : !string.Equals(role, target.Role, StringComparison.OrdinalIgnoreCase)) continue;
                named.Add((NameOf(node), id.GetInt32()));
            }
            if (target.Name is { } wanted)
            {
                wanted = Squash(wanted);
                var exact = named.Where(n => string.Equals(n.Name, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                named = exact.Count > 0 ? exact : named.Where(n => n.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            foreach (var (_, node) in named)
            {
                var resolved = await Send("DOM.resolveNode", new JsonObject { ["backendNodeId"] = node, ["executionContextId"] = world }, cancellationToken).ConfigureAwait(false);
                yield return resolved.GetProperty("object").GetProperty("objectId").GetString()!;
            }
        }

        private static string NameOf(JsonElement node) =>
            node.TryGetProperty("name", out var name) && name.TryGetProperty("value", out var value) ? Squash(value.GetString() ?? "") : "";

        private async Task<string> NameAsync(string element, CancellationToken cancellationToken)
        {
            var tree = await Send("Accessibility.getPartialAXTree", new JsonObject { ["objectId"] = element, ["fetchRelatives"] = false }, cancellationToken).ConfigureAwait(false);
            return tree.GetProperty("nodes").EnumerateArray().Select(NameOf).FirstOrDefault() ?? "";
        }

        private async Task<JsonElement?> CallAsync(string element, string function, CancellationToken cancellationToken, string? argument = null)
        {
            try
            {
                var result = await Send("Runtime.callFunctionOn", new JsonObject
                {
                    ["objectId"] = element, ["functionDeclaration"] = function, ["returnByValue"] = true,
                    ["arguments"] = argument is null ? new JsonArray() : new JsonArray(new JsonObject { ["value"] = argument }),
                }, cancellationToken).ConfigureAwait(false);
                return !result.TryGetProperty("exceptionDetails", out _) && result.GetProperty("result").TryGetProperty("value", out var value) ? value : null;
            }
            catch (CdpException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        private static string? Why(JsonElement? answer) =>
            answer is not { ValueKind: JsonValueKind.Object } o ? "it went away" : o.TryGetProperty("why", out var why) ? why.GetString() : null;

        private Task<JsonElement> MouseAsync(string type, double x, double y, CancellationToken cancellationToken) =>
            Send("Input.dispatchMouseEvent", new JsonObject
            {
                ["type"] = type, ["x"] = x, ["y"] = y, ["button"] = type == "mouseMoved" ? "none" : "left", ["clickCount"] = type == "mouseMoved" ? 0 : 1,
            }, cancellationToken);

        // When the document last changed; null once another document took its place, which is a change too.
        private async Task<double?> ChangesAsync(CancellationToken cancellationToken) =>
            await EvaluateAsync("globalThis.__pageAssay.last", cancellationToken).ConfigureAwait(false) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : null;

        // The window's picture and where it is scrolled to; with a box (left, top, right, bottom), only what is above, below and beside it.
        private async Task<string?> PictureAsync(double[]? around, CancellationToken cancellationToken)
        {
            if (await EvaluateAsync("[scrollX, scrollY, innerWidth, innerHeight]", cancellationToken).ConfigureAwait(false) is not { ValueKind: JsonValueKind.Array } view)
                return null;
            var v = view.EnumerateArray().Select(n => n.GetDouble()).ToArray();
            var parts = new List<string> { view.GetRawText() };
            if (around is not [var left, var top, var right, var bottom])
                parts.Add(await ShotAsync(null, cancellationToken).ConfigureAwait(false));
            else
            {
                (double X, double Y, double Right, double Bottom)[] sides =
                    [(0, 0, v[2], top), (0, bottom, v[2], v[3]), (0, top, left, bottom), (right, top, v[2], bottom)];
                foreach (var side in sides)
                {
                    var (x, y) = (Math.Max(0, side.X), Math.Max(0, side.Y));
                    var (width, height) = (Math.Min(v[2], side.Right) - x, Math.Min(v[3], side.Bottom) - y);
                    if (width < 1 || height < 1) continue;
                    parts.Add(await ShotAsync(new JsonObject { ["x"] = x + v[0], ["y"] = y + v[1], ["width"] = width, ["height"] = height, ["scale"] = 1 },
                        cancellationToken).ConfigureAwait(false));
                }
            }
            return string.Join('|', parts);
        }

        private async Task<string> ShotAsync(JsonObject? clip, CancellationToken cancellationToken)
        {
            var parameters = new JsonObject { ["format"] = "png" };
            if (clip is not null) parameters["clip"] = clip;
            return (await Send("Page.captureScreenshot", parameters, cancellationToken).ConfigureAwait(false)).GetProperty("data").GetString()!;
        }
    }
}
