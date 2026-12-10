namespace PageAssay;

/// <summary>An element of the page, as a step names it: by what a person (or a screen reader) calls it, or by a CSS selector.</summary>
public sealed record Target
{
    private Target() { }

    /// <summary>The accessible name, when the element is looked up by name.</summary>
    public string? Name { get; private init; }

    /// <summary>The accessibility role (<c>button</c>, <c>textbox</c>, <c>checkbox</c>, <c>row</c> …) that narrows a lookup by name, or stands alone.</summary>
    public string? Role { get; private init; }

    /// <summary>The CSS selector, when the element is looked up by selector.</summary>
    public string? Selector { get; private init; }

    /// <summary>With a selector: the accessible names of which the element's must contain one. Empty when any name will do.</summary>
    public IReadOnlyList<string> NamedAnyOf { get; private init; } = [];

    /// <summary>The elements the browser gives this accessible name — exactly, ignoring case; when none has exactly it, those whose
    /// name contains it. With <paramref name="role"/>, only elements of that role.</summary>
    public static Target Named(string name, string? role = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new Target { Name = name, Role = role };
    }

    /// <summary>Every element of an accessibility role, whatever its name.</summary>
    public static Target OfRole(string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        return new Target { Role = role };
    }

    /// <summary>The elements a CSS selector matches — only those whose accessible name contains one of <paramref name="namedAnyOf"/>
    /// (ignoring case), when any is given.</summary>
    public static Target Css(string selector, params string[] namedAnyOf)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);
        ArgumentNullException.ThrowIfNull(namedAnyOf);
        return new Target { Selector = selector, NamedAnyOf = [.. namedAnyOf] };
    }

    /// <summary><c>button "Add"</c>, <c>"Add"</c>, <c>button</c>, or the selector and its names.</summary>
    public override string ToString() => Selector is not null
        ? NamedAnyOf.Count == 0 ? Selector : $"{Selector} named {Quoted(NamedAnyOf)}"
        : (Name is null ? Role! : Role is null ? $"\"{Name}\"" : $"{Role} \"{Name}\"");

    internal static string Quoted(IEnumerable<string> anyOf) => string.Join(" or ", anyOf.Select(t => $"\"{t}\""));
}

/// <summary>
/// One thing a person would do with the page, or look for, once it settled. Steps run in order, in the first viewport and colour
/// scheme, with real mouse and keyboard input. A step that could not be done, or whose effect did not show, is an
/// <see cref="FindingKinds.Interaction"/> finding.
/// </summary>
public abstract record PageStep
{
    private protected PageStep() { }

    /// <summary>Press the first visible match. Unless <paramref name="maySeemIdle"/>, nothing changing afterwards is a finding: no change
    /// to the document or its picture, no request, dialog, download or window. Say so for a control whose effect a browser cannot
    /// show (copying to the clipboard, printing).</summary>
    public static PageStep Press(Target target, bool maySeemIdle = false) => new PressStep(NotNull(target), maySeemIdle);

    /// <summary>Replace what the first visible match (a text field, a date, a number, editable text) holds with <paramref name="text"/>.</summary>
    public static PageStep Fill(Target target, string text) => new FillStep(NotNull(target), text ?? throw new ArgumentNullException(nameof(text)));

    /// <summary>Choose an option of the first visible match (a <c>select</c>) by its label, or its value.</summary>
    public static PageStep Choose(Target target, string option) => new ChooseStep(NotNull(target), option ?? throw new ArgumentNullException(nameof(option)));

    /// <summary>Press Enter where the focus is — how a person submits a field without a button.</summary>
    public static PageStep Enter() => new EnterStep();

    /// <summary>Load the page again in the same storage: what follows sees only what the page kept.</summary>
    public static PageStep Reload() => new ReloadStep();

    /// <summary>Expect visible matches — holding <paramref name="text"/> in their text or value (ignoring case), when given: at least
    /// <paramref name="atLeast"/> of them, or exactly <paramref name="count"/> when given (0: none). With <paramref name="evenHidden"/>
    /// an element that is in the document but not shown counts too (a file field behind a styled label).</summary>
    public static PageStep Expect(Target target, string? text = null, int? count = null, int atLeast = 1, bool evenHidden = false)
    {
        if (count is not null) ArgumentOutOfRangeException.ThrowIfNegative(count.Value, nameof(count));
        ArgumentOutOfRangeException.ThrowIfLessThan(atLeast, 1);
        return new ExpectStep(NotNull(target), text is null ? [] : [text], count, atLeast, evenHidden);
    }

    /// <summary>Expect one of <paramref name="anyOf"/> somewhere in the page's visible text, ignoring case.</summary>
    public static PageStep ExpectText(params string[] anyOf)
    {
        ArgumentNullException.ThrowIfNull(anyOf);
        if (anyOf.Length == 0 || anyOf.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("A text to expect cannot be empty.", nameof(anyOf));
        return new ExpectStep(Target.Css("body"), [.. anyOf], null, 1, false);
    }

    private static Target NotNull(Target target) => target ?? throw new ArgumentNullException(nameof(target));
}

internal sealed record PressStep(Target Target, bool MaySeemIdle) : PageStep;
internal sealed record FillStep(Target Target, string Text) : PageStep;
internal sealed record ChooseStep(Target Target, string Option) : PageStep;
internal sealed record EnterStep : PageStep;
internal sealed record ReloadStep : PageStep;
internal sealed record ExpectStep(Target Target, IReadOnlyList<string> AnyOf, int? Count, int AtLeast, bool EvenHidden) : PageStep;
