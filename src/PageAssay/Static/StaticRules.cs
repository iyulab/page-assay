using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Acornima;
using Acornima.Ast;

namespace PageAssay.Static;

/// <summary>
/// The static half: reads a page's source without running it and reports what is wrong with its scripts, ids and references.
/// Inline scripts and handler attributes only — a script loaded from a file is not read.
/// </summary>
internal static partial class StaticRules
{
    private static readonly HashSet<string> BrowserGlobals = Names("browser-globals.txt");
    private static readonly HashSet<string> HandlerScope = Names("handler-scope.txt");

    private sealed record Draft(string Kind, Dictionary<string, JsonNode?> Fields, string? Anchor, (int Line, int Column) At);

    /// <summary>The findings of a page's source, in the order they appear in the file. <paramref name="origin"/> is the origin the
    /// page is served on, when known: URLs on it are not another host.</summary>
    public static List<Finding> Run(string html, Uri? origin, AssayOptions options)
    {
        var page = PageSource.Parse(html);
        var drafts = new List<Draft>();
        var units = new List<CodeUnit>();
        var broken = new List<(Draft Syntax, HashSet<string> Names)>();

        foreach (var script in page.Scripts)
        {
            try
            {
                var parser = new Parser();
                Node ast = script.Module ? parser.ParseModule(script.Code) : parser.ParseScript(script.Code);
                units.Add(new CodeUnit(units.Count, ast, script.Span, script, null));
            }
            catch (ParseErrorException e)
            {
                var syntax = SyntaxDraft(page, script.Span, e, $"script {script.Number}", "script:" + script.Hash);
                drafts.Add(syntax);
                broken.Add((syntax, WouldDefine(script.Code)));
            }
        }
        foreach (var handler in page.Handlers)
        {
            try
            {
                var ast = new Parser(new ParserOptions { AllowReturnOutsideFunction = true }).ParseScript(handler.Code);
                units.Add(new CodeUnit(units.Count, ast, handler.Span, null, handler));
            }
            catch (ParseErrorException e)
            {
                drafts.Add(SyntaxDraft(page, handler.Span, e, $"{handler.Event} attribute of {handler.Selector}", HandlerAnchor(handler)));
            }
        }

        // Handler attributes in markup a script writes (a string or template literal handed to innerHTML, insertAdjacentHTML …):
        // once the markup is in the document they run like any handler attribute, seeing only what is global. One built from
        // pieces may not parse on its own; that is not a defect of the page, so it is left out.
        foreach (var unit in units.Where(u => u.Script is not null).ToList())
            foreach (var written in WrittenHandlers(unit.Script!, unit.Ast))
            {
                try
                {
                    var ast = new Parser(new ParserOptions { AllowReturnOutsideFunction = true }).ParseScript(written.Code);
                    units.Add(new CodeUnit(units.Count, ast, written.Span, null, written));
                }
                catch (ParseErrorException) { }
            }

        var model = new ScopeModel(units);
        var hidden = UndefinedNames(page, model, units, drafts, broken, options.HostGlobals.ToHashSet(StringComparer.Ordinal));
        foreach (var (syntax, _) in broken)
            if (hidden.GetValueOrDefault(syntax) is var count and > 0)
                syntax.Fields["hides"] = count;
        MissingIds(page, model, drafts);
        DuplicateIds(page, drafts);
        OutsideReferences(page, model, origin, drafts);
        ReadsBeforeSet(page, model, units, drafts);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var findings = new List<Finding>();
        foreach (var draft in drafts.OrderBy(d => d.At.Line).ThenBy(d => d.At.Column))
        {
            var finding = new Finding(draft.Kind, options.Severities.TryGetValue(draft.Kind, out var s) ? s : FindingKinds.DefaultSeverity(draft.Kind),
                    FindingKinds.TextOf(draft.Kind, draft.Fields), null, draft.Fields)
                { Key = FindingKinds.KeyOf(draft.Kind, draft.Fields, draft.Anchor) };
            if (seen.Add(finding.Key)) findings.Add(finding); // the same defect again: reported where first seen
        }
        return findings;
    }

    private static Draft SyntaxDraft(PageSource page, SourceSpan span, ParseErrorException e, string source, string anchor)
    {
        var at = page.Locate(span, e.LineNumber, e.Column);
        return new Draft(FindingKinds.Syntax, Fields(("source", source), ("line", at.Line), ("column", at.Column), ("message", e.Description)),
            anchor, at);
    }

    // The handler attributes in the markup a script's string and template literals hold, each placed at its literal (a template's
    // expressions read as 0: what they hold is known only when the code runs).
    private static IEnumerable<HandlerAttribute> WrittenHandlers(InlineScript script, Node ast)
    {
        var pending = new Stack<Node>([ast]);
        while (pending.TryPop(out var node))
        {
            foreach (var child in node.ChildNodes) pending.Push(child);
            var text = node switch
            {
                StringLiteral literal => literal.Value,
                TemplateLiteral template => string.Join("0", template.Quasis.Select(q => q.Value.Cooked ?? "")),
                _ => null,
            };
            if (text is null || !text.Contains('<', StringComparison.Ordinal)) continue;
            var span = new SourceSpan(script.Span.Exact ? script.Span.Offset + node.Start : script.Span.Offset, false);
            foreach (Match tag in WrittenStartTag().Matches(text))
                foreach (Match handler in WrittenHandler().Matches(tag.Groups["attributes"].Value))
                {
                    var name = tag.Groups["tag"].Value.ToLowerInvariant();
                    yield return new HandlerAttribute(handler.Groups["event"].Value.ToLowerInvariant(),
                        System.Net.WebUtility.HtmlDecode(handler.Groups["code"].Value), name,
                        $"<{name}> written by script {script.Number}", $"written:{name}:{CodeHash(handler.Groups["code"].Value)}", span);
                }
        }
    }

    // The written handler's identity across versions: its tag and its own code, not the script around it (an edit elsewhere
    // in the script must leave the finding kept).
    private static string CodeHash(string code) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code)))[..12];

    [GeneratedRegex(@"<(?<tag>[A-Za-z][\w-]*)(?<attributes>[^<>]*)")]
    private static partial Regex WrittenStartTag();

    [GeneratedRegex("""\s(?<event>on[A-Za-z]+)\s*=\s*(?:"(?<code>[^"]*)"|'(?<code>[^']*)')""")]
    private static partial Regex WrittenHandler();

    private static string HandlerAnchor(HandlerAttribute handler) => $"handler:{handler.Anchor}:{handler.Event}";

    // Names a script that does not parse would have defined, read from its text: uses of them are effects of the parse failure.
    private static HashSet<string> WouldDefine(string code) =>
        new(Definitions().Matches(code).Select(m => m.Groups.Values.Skip(1).First(g => g.Success).Value), StringComparer.Ordinal);

    [GeneratedRegex(@"\bfunction\s*\*?\s*([A-Za-z_$][\w$]*)|\bclass\s+([A-Za-z_$][\w$]*)|\b(?:var|let|const)\s+([A-Za-z_$][\w$]*)|\b(?:window|globalThis|self)\.([A-Za-z_$][\w$]*)\s*=(?!=)")]
    private static partial Regex Definitions();

    // A name the code uses — calls, or reads as a value (an onclick = save, a value passed on) — that nothing defines: the use throws a
    // ReferenceError. A write (x = 1 makes a global) and typeof are not uses that throw. A read of a name the markup gives (an
    // element id, a name attribute) or of a function's own `arguments` finds a value; a call of one is still reported.
    private static Dictionary<Draft, int> UndefinedNames(PageSource page, ScopeModel model, List<CodeUnit> units, List<Draft> drafts,
        List<(Draft Syntax, HashSet<string> Names)> broken, HashSet<string> hostGlobals)
    {
        var hidden = new Dictionary<Draft, int>();
        // A script read from a file (a src, or a module an inline module imports), eval or with: what a name refers to cannot be
        // known from the inline source.
        if (page.HasScriptFiles || model.Imports.Count > 0 || model.Dynamic) return hidden;
        // Exists, but not where the call reaches: a name that can hold the function (a parameter or a catch binding of the same
        // name somewhere is not that function).
        var declared = model.Bindings.Where(b => b.Kind is not (BindingKind.Parameter or BindingKind.CatchParameter or BindingKind.SelfName))
            .Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        var counted = new HashSet<string>(StringComparer.Ordinal);
        HashSet<Node>? valueUses = null;
        foreach (var reference in model.References)
        {
            if ((reference.Use & (ReferenceUse.Call | ReferenceUse.Read)) == 0 || reference.Binding is not null) continue;
            var name = reference.Node.Name;
            var call = (reference.Use & ReferenceUse.Call) != 0;
            if (BrowserGlobals.Contains(name) || hostGlobals.Contains(name) || model.AssignedGlobals.Contains(name) || model.TypeOfNames.Contains(name)
                || (reference.Unit.Handler is not null && HandlerScope.Contains(name))
                || (!call && name == "arguments"))
                continue;
            // A name the markup gives finds the element. Read where a value is meant to be kept or shown — a field of an object
            // literal, a property set, text put together — it is the element itself, never what was typed into it.
            var element = !call && page.MarkupNames.Contains(name);
            if (element && !(valueUses ??= ValueUses(units)).Contains(reference.Node)) continue;
            var anchor = reference.Unit.Handler is { } handler ? HandlerAnchor(handler) : null;
            var reason = element ? "element" : declared.Contains(name) ? "not-global" : "undefined";
            if (broken.FirstOrDefault(b => b.Names.Contains(name)).Syntax is { } cause)
            {
                if (counted.Add($"{name}|{reason}|{anchor}")) hidden[cause] = hidden.GetValueOrDefault(cause) + 1;
                continue;
            }
            var at = At(page, reference.Unit, reference.Node);
            var use = call ? "call" : "read";
            drafts.Add(new Draft(FindingKinds.UndefinedName,
                Fields(("name", name), ("use", use), ("reason", reason), ("line", at.Line), ("column", at.Column)), anchor, at));
        }
        return hidden;
    }

    // The identifiers that stand where a value is kept or shown: a property's value in an object literal, the right side of a
    // property set (record.back = back), an operand of +, a part of a template literal. A name read there is meant as data.
    private static HashSet<Node> ValueUses(List<CodeUnit> units)
    {
        var uses = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        void Walk(Node node)
        {
            switch (node)
            {
                case ObjectExpression o:
                    foreach (var p in o.Properties)
                        if (p is Property { Shorthand: false, Value: Identifier v }) uses.Add(v);
                        else if (p is Property { Shorthand: true, Value: Identifier s }) uses.Add(s);
                    break;
                case AssignmentExpression { Left: MemberExpression, Right: Identifier r }:
                    uses.Add(r);
                    break;
                case BinaryExpression { Operator: Operator.Addition } b:
                    if (b.Left is Identifier l) uses.Add(l);
                    if (b.Right is Identifier rr) uses.Add(rr);
                    break;
                case TemplateLiteral t:
                    foreach (var e in t.Expressions) if (e is Identifier i) uses.Add(i);
                    break;
            }
            foreach (var child in node.ChildNodes) Walk(child);
        }
        foreach (var unit in units) Walk(unit.Ast);
        return uses;
    }

    private static void MissingIds(PageSource page, ScopeModel model, List<Draft> drafts)
    {
        if (model.Ids.Unknown) return;
        var ids = page.Ids.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var call in model.Calls)
        {
            if (call.Arguments is not [StringLiteral literal, ..]) continue;
            var id = call.Callee switch
            {
                MemberExpression { Computed: false, Object: Identifier { Name: "document" } document, Property: Identifier method }
                    when call.Scope.Lookup(document.Name) is null => method.Name switch
                    {
                        "getElementById" => literal.Value,
                        "querySelector" or "querySelectorAll" => LeadingId(literal.Value),
                        _ => null,
                    },
                Identifier name when call.Scope.Lookup(name.Name) is { } binding => LookupHelper(model, binding) switch
                {
                    HelperTakes.Id => literal.Value,
                    HelperTakes.Selector => LeadingId(literal.Value),
                    _ => null,
                },
                _ => null,
            };
            if (string.IsNullOrEmpty(id) || ids.Contains(id) || page.TemplateIds.Contains(id) || model.Ids.MayExist(id)) continue;
            var at = At(page, call.Unit, literal);
            drafts.Add(new Draft(FindingKinds.MissingId, Fields(("id", id), ("line", at.Line), ("column", at.Column)), null, at));
        }
    }

    private enum HelperTakes { Neither, Id, Selector }

    // A function of the page that does nothing but hand its first parameter to a lookup — const $ = id => document.getElementById(id) —
    // and is never given another value: calling it with a literal looks that literal up.
    private static HelperTakes LookupHelper(ScopeModel model, Binding binding)
    {
        if (binding.Function is not { } function || function.Params is not [Identifier parameter, ..]) return HelperTakes.Neither;
        var body = function.Body is BlockStatement { Body: [ReturnStatement { Argument: { } returned }] } ? returned : function.Body;
        if (body is not CallExpression
            {
                Callee: MemberExpression { Computed: false, Object: Identifier { Name: "document" } document, Property: Identifier method },
                Arguments: [var argument],
            }
            || binding.Scope.Lookup(document.Name) is not null
            || model.References.Any(r => r.Binding == binding && r.Node != binding.Declaration && (r.Use & ReferenceUse.Write) != 0))
            return HelperTakes.Neither;
        return (method.Name, argument) switch
        {
            ("getElementById", Identifier a) when a.Name == parameter.Name => HelperTakes.Id,
            ("querySelector" or "querySelectorAll", Identifier a) when a.Name == parameter.Name => HelperTakes.Selector,
            ("querySelector" or "querySelectorAll", NonLogicalBinaryExpression { Operator: Operator.Addition, Left: StringLiteral { Value: "#" }, Right: Identifier a })
                when a.Name == parameter.Name => HelperTakes.Id,
            _ => HelperTakes.Neither,
        };
    }

    // The id a selector starts with (#x, #x .y, #x > li); null for anything else, an escaped or listed selector included.
    private static string? LeadingId(string selector)
    {
        selector = selector.Trim();
        if (!selector.StartsWith('#') || selector.Contains(',', StringComparison.Ordinal) || selector.Contains('\\', StringComparison.Ordinal))
            return null;
        var end = 1;
        while (end < selector.Length && (char.IsLetterOrDigit(selector[end]) || selector[end] is '-' or '_' || selector[end] > 0x7F)) end++;
        return end > 1 ? selector[1..end] : null;
    }

    private static void DuplicateIds(PageSource page, List<Draft> drafts)
    {
        foreach (var group in page.Ids.GroupBy(i => i.Id, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            var lines = group.Select(i => page.Locate(i.Offset).Line).ToList();
            var at = page.Locate(group.First().Offset);
            drafts.Add(new Draft(FindingKinds.DuplicateId, Fields(("id", group.Key), ("count", lines.Count),
                ("lines", new JsonArray(lines.Select(l => (JsonNode)l).ToArray()))), null, at));
        }
    }

    private static void OutsideReferences(PageSource page, ScopeModel model, Uri? origin, List<Draft> drafts)
    {
        void Add(string rule, string url, bool code, (int Line, int Column) at)
        {
            if (OutsideHost(url, origin) is { } host)
                drafts.Add(new Draft(FindingKinds.OutsideReference,
                    Fields(("rule", rule), ("url", url), ("code", code), ("line", at.Line), ("column", at.Column)), host, at));
        }

        foreach (var url in page.Urls) Add(url.Rule, url.Url, url.Code, page.Locate(url.Offset));
        foreach (var style in page.Styles)
            foreach (var (rule, url, offset) in CssUrls.Scan(style.Css))
                Add(rule, url, false, page.Locate(style.Span.Exact ? style.Span.Offset + offset : style.Span.Offset));
        foreach (var (source, specifier, unit) in model.Imports)
            Add("import", specifier, true, At(page, unit, source));
        foreach (var call in model.Calls)
        {
            var isFetch = call.Callee switch
            {
                Identifier { Name: "fetch" } id => call.Scope.Lookup(id.Name) is null,
                MemberExpression { Computed: false, Object: Identifier { Name: "window" or "globalThis" or "self" }, Property: Identifier { Name: "fetch" } } => true,
                _ => false,
            };
            if (!isFetch || call.Arguments.Count == 0) continue;
            var url = call.Arguments[0] switch
            {
                StringLiteral s => s.Value,
                TemplateLiteral t => t.Quasis[0].Value.Cooked,
                _ => null,
            };
            if (url is not null) Add("fetch", url, true, At(page, call.Unit, call.Arguments[0]));
        }
    }

    // The host of an absolute or protocol-relative URL that is not the page's own origin; null for everything else (a relative
    // URL, data:, blob:, a fragment, mailto: and the like).
    private static string? OutsideHost(string url, Uri? origin)
    {
        url = url.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal)) url = (origin?.Scheme ?? "https") + ":" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "ws" or "wss") || uri.Host.Length == 0)
            return null;
        var sameOrigin = origin is not null && string.Equals(uri.Host, origin.Host, StringComparison.OrdinalIgnoreCase)
            && uri.Port == origin.Port && Secure(uri.Scheme) == Secure(origin.Scheme);
        return sameOrigin ? null : uri.Host;
    }

    private static bool Secure(string scheme) => scheme is "https" or "wss";

    private static void ReadsBeforeSet(PageSource page, ScopeModel model, List<CodeUnit> units, List<Draft> drafts)
    {
        foreach (var read in StartOrder.Follow(model, units))
        {
            var at = At(page, read.Unit, read.Read);
            var set = read.Binding.SetAt!.Value;
            var fields = Fields(("name", read.Binding.Name), ("call", read.Call), ("line", at.Line), ("column", at.Column),
                ("setAt", At(page, set.Unit, set.Node).Line), ("error", read.Error));
            if (read.CalledAt is { } calledAt) fields["calledAt"] = At(page, calledAt.Unit, calledAt.Node).Line;
            drafts.Add(new Draft(FindingKinds.ReadBeforeSet, fields, null, at));
        }
    }

    private static (int Line, int Column) At(PageSource page, CodeUnit unit, Node node) =>
        page.Locate(unit.Span, node.Location.Start.Line, node.Location.Start.Column);

    private static Dictionary<string, JsonNode?> Fields(params (string Name, JsonNode? Value)[] fields) =>
        fields.Where(f => f.Value is not null).ToDictionary(f => f.Name, f => f.Value, StringComparer.Ordinal);

    private static HashSet<string> Names(string resource)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("PageAssay.Static." + resource)
            ?? throw new InvalidOperationException($"The embedded list {resource} is missing.");
        using var reader = new StreamReader(stream);
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
            if (line.Length > 0 && line[0] != '#') names.Add(line.Trim());
        return names;
    }
}
