using System.Collections.Concurrent;
using Microsoft.AspNetCore.Components;

namespace Quasar.Ui.Components;

/// <summary>
/// Base class for native controls that take a class, extra attributes and, where it applies, a tone.
/// It shares the parameters and one cached tone-class lookup. It shares no CSS: every control keeps its own
/// classes and its own tokens, so styling one control never changes another.
/// </summary>
public abstract class QuasarStyledComponent : ComponentBase
{
    // One row per control name, one entry per tone, built once and never rebuilt per render. The kit's controls use five
    // names; the cap stops a derived control that passes ever-new names from growing the table without end. Past it a
    // tone class is built on each call instead.
    private const int MaxToneRows = 64;

    private static readonly ConcurrentDictionary<string, string?[]> ToneRows = new(StringComparer.Ordinal);

    /// <summary>Additional class applied to the component's root element.</summary>
    [Parameter] public string? Class { get; set; }

    /// <summary>
    /// Additional attributes forwarded to the component's primary native element, such as
    /// <c language="html">autocomplete</c> or <c language="html">data-*</c>.
    /// Names and values are trusted markup from the caller; a name must be a compile-time literal, never built from
    /// page or plugin data. Empty and malformed names, event handler names (<c language="html">on*</c>), Blazor's
    /// <c language="html">__internal_*</c> directives, form submission overrides (<c language="html">form</c>,
    /// <c language="html">formaction</c>, <c language="html">formmethod</c>, <c language="html">formtarget</c>,
    /// <c language="html">formenctype</c>, <c language="html">formnovalidate</c>), <c language="html">srcdoc</c>,
    /// <c language="html">xlink:href</c>, <c language="html">ping</c> and <c language="html">attributionsrc</c> are
    /// dropped.
    /// </summary>
    [Parameter(CaptureUnmatchedValues = true)]
    public IReadOnlyDictionary<string, object>? AdditionalAttributes { get; set; }

    // The component's services, used only to find the host's logger for QuasarWarnings.
    [Inject] internal IServiceProvider? QuasarServices { get; set; }

    private QuasarWarnings? _warnings;

    // Reports mistakes in the page's parameters or data to the host's log, once per mistake; created on the first one.
    internal QuasarWarnings Warnings => _warnings ??= new QuasarWarnings(QuasarServices, GetType());

    private IReadOnlyDictionary<string, object>? _attributesFor;
    private IReadOnlyDictionary<string, object>? _attributesWithoutStyle;
    private string? _callerStyle;

    // The caller's attributes without "style": a control whose element needs a style of its own (an anchor name, a length)
    // splats these and draws JoinStyle(own), which puts the caller's style last: a caller's declaration for the same
    // property replaces the control's, as trusted CSS. Unlike the navigation controls' anchors, this helper does not
    // protect the own declaration; callers that need it must not set the same property. Built when the
    // attributes change, not on every render.
    internal IReadOnlyDictionary<string, object>? AttributesWithoutStyle
    {
        get
        {
            SplitAttributes();
            return _attributesWithoutStyle;
        }
    }

    // The control's own declarations followed by the caller's style, when there is one.
    internal string? JoinStyle(string? own)
    {
        SplitAttributes();
        if (string.IsNullOrWhiteSpace(_callerStyle))
            return own;

        if (string.IsNullOrWhiteSpace(own))
            return _callerStyle;

        // Joined again only when one of the two parts changes, not on every render.
        if (_joinedStyle is null || !string.Equals(own, _joinedOwn, StringComparison.Ordinal)
            || !ReferenceEquals(_callerStyle, _joinedCaller))
        {
            _joinedOwn = own;
            _joinedCaller = _callerStyle;
            _joinedStyle = own + ";" + _callerStyle;
        }

        return _joinedStyle;
    }

    // The text of a name parameter (Label, Name), or null when it is empty or blank, so a control never draws aria-label="".
    internal static string? Named(string? name) => string.IsNullOrWhiteSpace(name) ? null : name;

    private string? _joinedOwn;
    private string? _joinedCaller;
    private string? _joinedStyle;

    private void SplitAttributes()
    {
        var attributes = AdditionalAttributes;
        // Blazor passes a new dictionary on every parameter set, so they are compared by content.
        if (QuasarAttributes.Same(attributes, _attributesFor))
            return;

        _attributesFor = QuasarAttributes.Snapshot(attributes);
        _callerStyle = null;
        if (attributes is null)
        {
            _attributesWithoutStyle = null;
            return;
        }

        var hasStyle = false;
        foreach (var (name, value) in attributes)
        {
            if (string.Equals(name, "style", StringComparison.OrdinalIgnoreCase))
            {
                // A style that is not text (a value the page built itself) is drawn as its text, as every other attribute is.
                _callerStyle = value?.ToString();
                hasStyle = true;
                break;
            }
        }

        // Without a style the caller's attributes go through the filter as they are.
        if (!hasStyle)
        {
            _attributesWithoutStyle = QuasarAttributes.Safe(attributes);
            return;
        }

        var rest = new Dictionary<string, object>(attributes.Count, StringComparer.Ordinal);
        foreach (var (name, value) in attributes)
        {
            if (!string.Equals(name, "style", StringComparison.OrdinalIgnoreCase))
                rest[name] = value;
        }

        _attributesWithoutStyle = QuasarAttributes.Safe(rest);
    }

    /// <summary>
    /// Returns the class a control uses for a tone, such as <c language="text">quasar-checkbox-tone-error</c>,
    /// or <see langword="null"/> for no tone or the default tone. The strings are built once per control name, for the first 64 names.
    /// </summary>
    /// <param name="control">The control's own CSS name, for example <c language="text">checkbox</c>.</param>
    /// <param name="tone">The requested tone, or <see langword="null"/> when none is set.</param>
    protected static string? ToneClass(string control, QuasarTone? tone)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(control);

        // Default, and a number that is not a defined tone, have no class.
        if (tone is not { } value || ToneName(value) is not { } name)
            return null;

        if (!ToneRows.TryGetValue(control, out var row))
        {
            if (ToneRows.Count >= MaxToneRows)
                return ComposeToneClass(control, name);

            row = ToneRows.GetOrAdd(control, static key => BuildToneRow(key));
        }

        return row[(int)value];
    }

    private static string?[] BuildToneRow(string control)
    {
        var tones = Enum.GetValues<QuasarTone>();
        var row = new string?[(int)tones.Max() + 1];
        foreach (var tone in tones)
        {
            if (ToneName(tone) is { } name)
                row[(int)tone] = ComposeToneClass(control, name);
        }

        return row;
    }

    private static string ComposeToneClass(string control, string toneName) => $"quasar-{control}-tone-{toneName}";

    // The tone's name as it appears in the CSS class: the enum name in lower case. Default has none.
    private static string? ToneName(QuasarTone tone) => tone switch
    {
        QuasarTone.Primary => "primary",
        QuasarTone.Secondary => "secondary",
        QuasarTone.Info => "info",
        QuasarTone.Success => "success",
        QuasarTone.Warning => "warning",
        QuasarTone.Error => "error",
        _ => null,
    };
}
