namespace PageAssay.Tests;

public sealed class StepTests(BrowserFixture fixture) : IClassFixture<BrowserFixture>, IDisposable
{
    private readonly TestSite _site = new();

    public void Dispose() => _site.Dispose();

    // A small list: adds what the field holds, keeps it in storage (unless told not to), removes after asking.
    private static string List(string save = "localStorage.items = JSON.stringify(items);", string extra = "") => $$"""
        <!doctype html><html lang="en"><title>List</title>
        <style>body { font: 16px sans-serif; color: #111; background: #fff } {{extra}}</style>
        <form id="f"><label>Item <input id="item"></label> <label>When <input type="date" id="day"></label>
        <label>Kind <select id="kind"><option value="a">Apples</option><option value="b">Pears</option></select></label>
        <button>Add</button></form>
        <ul id="list"></ul>
        <script>
        const items = JSON.parse(localStorage.items || '[]');
        function draw() {
          list.replaceChildren(...items.map((t, i) => {
            const li = document.createElement('li'); li.append(t + ' ');
            const b = document.createElement('button'); b.textContent = 'Remove ' + t; b.onclick = () => { if (confirm('Sure?')) { items.splice(i, 1); save(); } };
            li.append(b); return li; }));
        }
        function save() { {{save}} draw(); }
        f.onsubmit = (e) => { e.preventDefault(); items.push([item.value, day.value, kind.value].join('/')); save(); };
        draw();
        </script></html>
        """;

    private async Task<AssayReport> Run(string html, params PageStep[] steps) => await Run(html, new AssayOptions { Steps = steps });

    private async Task<AssayReport> Run(string html, AssayOptions options)
    {
        Assert.SkipWhen(fixture.Browser is null, "No browser installed.");
        options = options with { StepTimeout = TimeSpan.FromMilliseconds(800), QuietPeriod = TimeSpan.FromMilliseconds(150) };
        return await Assayer.RunAsync(fixture.Browser!, _site.Page("index.html", html), options, TestContext.Current.CancellationToken);
    }

    private static List<Finding> Failed(AssayReport report) => report.Findings.Where(f => f.Kind == FindingKinds.Interaction).ToList();

    private static string? Field(Finding finding, string name) => finding.Fields.GetValueOrDefault(name)?.ToString();

    [Fact]
    public async Task A_page_that_does_what_the_steps_expect_has_no_finding()
    {
        var report = await Run(List(),
            PageStep.Fill(Target.Named("Item", "textbox"), "milk"),
            PageStep.Fill(Target.Css("#day"), "2030-01-02"),
            PageStep.Choose(Target.Named("Kind"), "Pears"),
            PageStep.Press(Target.Named("Add", "button")),
            PageStep.Expect(Target.OfRole("listitem"), "milk/2030-01-02/b", 1),
            PageStep.Fill(Target.Css("#item"), "bread"),
            PageStep.Enter(),
            PageStep.Expect(Target.Css("li"), count: 2),
            PageStep.Reload(),
            PageStep.ExpectText("bread/"),
            PageStep.Press(Target.Named("remove milk")),
            PageStep.Expect(Target.Css("li"), "milk", 0));
        Assert.Empty(report.Findings);
        Assert.True(report.Context.Static);
    }

    [Fact]
    public async Task Filling_replaces_what_the_field_held_and_the_page_hears_it()
    {
        const string html = "<!doctype html><html lang=en><title>t</title><label>Name <input id=n value=old oninput=\"o.textContent='['+n.value+']'\"></label><p id=o>-</p>";
        Assert.Empty(Failed(await Run(html, PageStep.Fill(Target.Named("Name"), "new"), PageStep.Expect(Target.Css("#o"), "[new]"), PageStep.Expect(Target.Named("Name"), "new"),
            PageStep.Fill(Target.Named("Name"), ""), PageStep.Expect(Target.Css("#o"), "[]"))));
    }

    [Fact]
    public async Task What_the_page_did_not_keep_is_missed_after_a_reload()
    {
        var report = await Run(List(save: ""),
            PageStep.Fill(Target.Css("#item"), "milk"), PageStep.Press(Target.Named("Add")), PageStep.ExpectText("milk"),
            PageStep.Reload(), PageStep.Expect(Target.Css("li"), "milk"));
        var finding = Assert.Single(report.Findings);
        Assert.Equal(("interaction", Severity.Block, Phase.Use), (finding.Kind, finding.Severity, finding.Phase));
        Assert.Equal("Step 5, expect li: expected it to be shown holding \"milk\", but none is shown.", finding.Text);
    }

    [Fact]
    public async Task A_button_that_does_nothing_is_a_finding_and_the_steps_go_on()
    {
        const string html = "<!doctype html><html lang=en><title>t</title><style>button:hover{background:#ff0}button:active{background:#0a0}button:focus{background:#00f;outline:3px solid red}</style><div style='height:1500px'></div><button>Save</button><button onclick=\"0\">Copy</button>";
        var report = await Run(html, PageStep.Press(Target.Named("Save")), PageStep.Press(Target.Named("Copy"), maySeemIdle: true), PageStep.Expect(Target.Named("Gone")));
        Assert.Equal([("1", "nothing changed"), ("3", "none is shown")], Failed(report).Select(f => (Field(f, "step")!, Field(f, "observed")!)));
    }

    [Fact]
    public async Task A_press_that_only_paints_or_only_asks_is_a_response()
    {
        const string html = """
            <!doctype html><html lang=en><title>t</title><canvas id=c width=50 height=50></canvas>
            <button onclick="c.getContext('2d').fillRect(0,0,50,50)">Paint</button><button onclick="alert('hi')">Ask</button><label><input type=checkbox>Tick</label>
            <button onclick="const a=document.createElement('a');a.href=window.URL.createObjectURL(new Blob(['x']));a.download='x.txt';a.click()">Export</button>
            """;
        var report = await Run(html, PageStep.Press(Target.Named("Paint")), PageStep.Press(Target.Named("Ask")), PageStep.Press(Target.Named("Export")), PageStep.Press(Target.Named("Tick", "checkbox")));
        Assert.Empty(Failed(report));
    }

    [Theory]
    [InlineData("<button disabled>Go</button>", "it is disabled")]
    [InlineData("<button>Go</button><div id=veil style='position:fixed;inset:0'></div>", "div#veil covers it")]
    [InlineData("<button style='visibility:hidden'>Go</button>", "none is shown")]
    public async Task A_control_a_person_cannot_press_ends_the_steps(string body, string why)
    {
        var report = await Run("<!doctype html><html lang=en><title>t</title>" + body, PageStep.Press(Target.Css("button")), PageStep.ExpectText("never"));
        var finding = Assert.Single(Failed(report));
        Assert.Equal((why, "1"), (Field(finding, "observed"), Field(finding, "skipped")));
    }

    [Fact]
    public async Task A_press_that_only_paints_is_seen_in_a_scrolled_page()
    {
        const string html = """
            <!doctype html><html lang=en><title>t</title><div style="height:1500px"></div><canvas id=c width=50 height=50></canvas>
            <button onclick="c.getContext('2d').fillRect(0,0,50,50)">Paint</button><div style="height:1500px"></div>
            """;
        Assert.Empty(Failed(await Run(html, PageStep.Press(Target.Named("Paint")))));
    }

    [Fact]
    public async Task What_must_exist_is_asked_by_selector_names_and_number()
    {
        const string html = """
            <!doctype html><html lang=en><title>t</title><style>h1{text-transform:uppercase}</style><h1>Monthly report</h1>
            <button>Save as file</button><button aria-label="Print page">P</button><label>Open<input type=file style="display:none"></label>
            """;
        Assert.Empty(Failed(await Run(html,
            PageStep.Expect(Target.Css("button", "export", "save")), PageStep.Expect(Target.Css("button", "print"), count: 1), PageStep.Expect(Target.Css("button"), atLeast: 2),
            PageStep.Expect(Target.Css("input[type=file]"), evenHidden: true), PageStep.ExpectText("weekly", "Monthly report"))));
        // Every one that is missing is named, however many: one left out would read as met.
        var missing = Failed(await Run(html, new AssayOptions
        {
            TotalLimit = 2,
            Steps = [PageStep.Expect(Target.Css("button", "export", "send")), PageStep.Expect(Target.Css("button"), atLeast: 3), PageStep.Expect(Target.Css("input[type=file]")),
                PageStep.ExpectText("weekly", "yearly"), PageStep.Expect(Target.Css("canvas"), evenHidden: true)],
        }));
        Assert.Equal([
            "Step 1, expect button named \"export\" or \"send\": expected it to be shown, but none is shown.",
            "Step 2, expect button: expected at least 3 shown, but there are 2.",
            "Step 3, expect input[type=file]: expected it to be shown, but none is shown.",
            "Step 4, expect body: expected it to be shown holding \"weekly\" or \"yearly\", but it holds \"MONTHLY REPORT Save as filePOpen\".",
            "Step 5, expect canvas: expected it to be in the document, but none is there.",
        ], missing.Select(f => f.Text));
    }

    [Fact]
    public async Task The_answer_to_a_dialog_is_the_callers()
    {
        PageStep[] steps = [PageStep.Fill(Target.Css("#item"), "milk"), PageStep.Enter(), PageStep.Press(Target.Named("Remove milk")), PageStep.Expect(Target.Css("li"), count: 1)];
        Assert.Empty(Failed(await Run(List(), new AssayOptions { Steps = steps, AcceptDialogs = false })));
        Assert.Equal("none is shown", Field(Assert.Single(Failed(await Run(List(), steps))), "observed"));
    }

    [Fact]
    public async Task A_dialog_while_the_page_loads_does_not_hold_the_run()
    {
        var report = await Run("<!doctype html><html lang=en><title>t</title><script>alert(1)</script><p>after");
        Assert.True(report.Loaded);
        Assert.NotNull(report.SettledMs);
    }

    [Fact]
    public async Task The_screen_the_steps_filled_is_looked_at_and_an_error_names_its_step()
    {
        var html = List(extra: "li { color: #ccc }").Replace("e.preventDefault();", "e.preventDefault(); setTimeout(() => { missing.call(); });", StringComparison.Ordinal);
        var report = await Run(html, new AssayOptions
        {
            StaticRules = false, ColorSchemes = ["light"],
            Steps = [PageStep.Fill(Target.Css("#item"), "milk"), PageStep.Press(Target.Named("Add")), PageStep.Reload()],
        });
        Assert.Equal("2", Field(Assert.Single(report.Findings, f => f.Kind == FindingKinds.Uncaught), "afterStep"));
        Assert.Equal("3", Field(Assert.Single(report.Findings, f => f.Kind == FindingKinds.TextContrast), "afterStep"));
        Assert.Empty(Failed(report));
    }

    [Fact]
    public async Task What_is_wrong_before_the_steps_is_reported_once()
    {
        var report = await Run("<!doctype html><html lang=en><title>t</title><input><script>console.error('x')</script>", PageStep.Reload());
        Assert.Equal([FindingKinds.ConsoleError, FindingKinds.UnnamedField], report.Findings.Select(f => f.Kind));
        Assert.All(report.Findings, f => Assert.False(f.Fields.ContainsKey("afterStep")));
    }

    [Fact]
    public async Task A_failed_step_is_the_same_finding_in_both_versions()
    {
        Assert.SkipWhen(fixture.Browser is null, "No browser installed.");
        const string dead = "<!doctype html><html lang=en><title>t</title><button>Save</button>";
        var options = new AssayOptions { Steps = [PageStep.Press(Target.Named("Save"))], StepTimeout = TimeSpan.FromMilliseconds(500) };
        var report = await Assayer.CompareAsync(fixture.Browser!, _site.Page("a.html", dead), _site.Page("b.html", dead + "<p>more"), options, TestContext.Current.CancellationToken);
        Assert.Equal(Comparison.Kept, Assert.Single(Failed(report)).Status);
    }

    [Fact]
    public async Task A_selector_that_does_not_parse_is_the_callers_error() =>
        await Assert.ThrowsAsync<ArgumentException>(() => Run("<!doctype html><title>t</title>", PageStep.Press(Target.Css("li["))));
}
