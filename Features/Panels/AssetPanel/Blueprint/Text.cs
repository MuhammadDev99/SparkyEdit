namespace SparkyEdit.AssetPanel;

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

/// <summary>Horizontal alignment of the lines of a <see cref="TextAsset"/> inside its own box. Names are part of the project file: never rename a member, only add.</summary>
public enum TextAlign
{
    Left,
    Center,
    Right,
}

/// <summary>
/// Text written on the screen, in the asset panel. Nothing to import: it is ready the moment it is added (like a <see cref="PrimitiveAsset"/>).
/// It plays as a <see cref="SparkyEdit.TimelinePanel.Core.ClipType.Text"/> clip, a flat 2D layer by default (the Transform effect's 3D switch puts it into the 3D scene): the clip's Transform (Position, Scale, Rotation, Anchor, Corner Pin) and
/// Opacity move and fade it and can be keyframed like those of any picture, and the shader effects of the Effects panel apply to it too.
///
/// How it is drawn: <c>TextRasterizer</c> draws the text into a transparent PNG (a few KB, in the temp folder, made again whenever it is missing) and the still-image
/// pipeline shows that picture. The PNG's name is <see cref="RenderKey"/>, so changing ANY field below makes a new picture and the viewers notice by themselves.
/// Every field is saved with the project; nothing here is a file reference.
/// </summary>
public sealed class TextAsset : Asset
{
    public override AssetType Type => AssetType.Text;

    private string _text = "Your text";
    private string _fontFamily = "Segoe UI";
    private double _fontSize = 96;
    private bool _bold = true;
    private bool _italic;
    private TextAlign _align = TextAlign.Center;
    private double _lineSpacing = 1.1;
    private uint _color = 0xFFFFFFFF;
    private double _outlineWidth;
    private uint _outlineColor = 0xFF000000;
    private bool _shadow;
    private uint _shadowColor = 0xFF000000;
    private double _shadowOpacity = 170.0 / 255.0;
    private double _shadowBlur = 4;
    private double _shadowX = 6;
    private double _shadowY = 6;
    private double _shadowSpread;
    private bool _background;
    private uint _bgColor = 0xFF000000;
    private double _bgOpacity = 0.8;
    private double _bgExpand = 16;
    private double _bgRadius = 12;
    private double _bgSmooth;
    private int _caret = -1;
    private int _anchor = -1;
    private LetterAnimation _letters;
    private double _extrudeDepth;
    private uint _extrudeColor = 0xFF3C4468;
    private WordSyncState _wordSync;
    private IReadOnlyList<WordTime> _wordTimes = Array.Empty<WordTime>();
    private IReadOnlyList<TextSpan> _baseSpans = TextSpans.None;
    private IReadOnlyList<TextSpan> _spans = TextSpans.None;
    private string _spansKey = string.Empty;
    private string _spansLayoutKey = string.Empty;
    private int _holdStart = -1;
    private int _holdEnd = -1;
    private string? _key;

    /// <summary>The text itself. Line breaks (\n) start a new line.</summary>
    public string Text
    {
        get => _text;
        set
        {
            string v = value ?? string.Empty;
            if (_spans.Count > 0 && !string.Equals(v, _text, StringComparison.Ordinal))
                SetSpans(TextSpans.Adapt(_spans, _text, v)); // the looks of the parts follow the letters they were given to
            _text = v;
            _key = null;
        }
    }

    /// <summary>
    /// Parts of the text that look different from the rest (a bigger word, another colour ...), see <see cref="TextSpan"/>. Saved with the project. The list is replaced as a whole, never edited
    /// (use <see cref="TextSpans"/> to make the new one); a change of the text keeps them on their letters (see <see cref="ReplaceText"/>).
    /// </summary>
    public IReadOnlyList<TextSpan> Spans
    {
        get => _spans;
        set => SetSpans(TextSpans.Normalize(value, TextSpans.NormalizeText(_text).Length));
    }

    private void SetSpans(IReadOnlyList<TextSpan> spans)
    {
        _baseSpans = spans;
        _spans = spans;
        _spansKey = TextSpans.Key(spans);
        _spansLayoutKey = TextSpans.LayoutKey(spans);
        _key = null;
    }

    /// <summary>
    /// A range of the text that stays marked (a dimmed highlight) while the typing is over, so the Text Style panel can still tell which letters it changes. Never saved, never exported
    /// (<see cref="TextStyleTarget"/> takes it away when the panel is left). -1 / -1 = none.
    /// </summary>
    public int HoldStart => _holdStart;

    public int HoldEnd => _holdEnd;

    public void SetHold(int start, int end)
    {
        if (end <= start)
            start = end = -1;
        if (start == _holdStart && end == _holdEnd)
            return;
        _holdStart = start;
        _holdEnd = end;
        _key = null;
    }

    /// <summary>Takes over the spans of <paramref name="other"/> as they are (the very same list, so a styled copy of a text can tell that nothing changed).</summary>
    public void CopySpansFrom(TextAsset other)
    {
        if (ReferenceEquals(_baseSpans, other._baseSpans) && ReferenceEquals(_spans, other._baseSpans))
            return;
        _baseSpans = other._baseSpans;
        _spans = other._baseSpans;
        _spansKey = other._spansKey;
        _spansLayoutKey = other._spansLayoutKey;
        _key = null;
    }

    /// <summary>The spans the text itself has (what <see cref="Spans"/> is without the colours Word Sync puts on the word being said). The same list as <see cref="Spans"/> unless Word Sync tints a word.</summary>
    public IReadOnlyList<TextSpan> BaseSpans => _baseSpans;

    /// <summary>
    /// Puts <paramref name="tinted"/> (the base spans with colours added, see <see cref="TextWords.Tinted"/>) on the text for this picture only. Used on the styled copy of a text that
    /// <see cref="TextStyling.Resolve"/> hands the renderer; <see cref="BaseSpans"/> stays what the asset has.
    /// </summary>
    public void ShowSpans(IReadOnlyList<TextSpan> tinted)
    {
        if (ReferenceEquals(tinted, _spans))
            return;
        _spans = tinted;
        _spansKey = TextSpans.Key(tinted);
        _spansLayoutKey = TextSpans.LayoutKey(tinted);
        _key = null;
    }

    /// <summary>
    /// Replaces characters [<paramref name="start"/>, <paramref name="end"/>) of the text (line breaks as single \n, see <see cref="TextSpans.NormalizeText"/>) by <paramref name="insert"/>.
    /// What is typed takes the look of the letter in front of it; the looks of the other parts stay on their letters.
    /// </summary>
    public void ReplaceText(int start, int end, string insert)
    {
        string text = TextSpans.NormalizeText(_text);
        start = Math.Clamp(start, 0, text.Length);
        end = Math.Clamp(end, start, text.Length);
        insert ??= string.Empty;
        if (_spans.Count > 0)
            SetSpans(TextSpans.Replace(_spans, text.Length, start, end, insert.Length));
        _text = text.Remove(start, end - start).Insert(start, insert);
        _holdStart = _holdEnd = -1; // the marked letters are not the same any more
        _key = null;
    }

    /// <summary>Name of an installed font family. A family that is not installed falls back to the system default.</summary>
    public string FontFamily { get => _fontFamily; set { _fontFamily = string.IsNullOrWhiteSpace(value) ? "Segoe UI" : value; _key = null; } }

    /// <summary>Height of the letters in pixels of the project's canvas: at Scale 100% one pixel of the text is one pixel of the picture.</summary>
    public double FontSize { get => _fontSize; set { _fontSize = Math.Clamp(double.IsFinite(value) ? value : 96, 4, 1000); _key = null; } }

    public bool Bold { get => _bold; set { _bold = value; _key = null; } }

    public bool Italic { get => _italic; set { _italic = value; _key = null; } }

    public TextAlign Align { get => _align; set { _align = Enum.IsDefined(value) ? value : TextAlign.Center; _key = null; } }

    /// <summary>Distance between two lines as a multiple of the font's own line height (1 = as the font says).</summary>
    public double LineSpacing { get => _lineSpacing; set { _lineSpacing = Math.Clamp(double.IsFinite(value) ? value : 1.1, 0.5, 4); _key = null; } }

    /// <summary>Colour of the letters as sRGB 0xAARRGGBB (straight alpha).</summary>
    public uint Color { get => _color; set { _color = value; _key = null; } }

    /// <summary>Thickness of the outline around the letters in pixels (0 = no outline).</summary>
    public double OutlineWidth { get => _outlineWidth; set { _outlineWidth = Math.Clamp(double.IsFinite(value) ? value : 0, 0, 100); _key = null; } }

    /// <summary>Colour of the outline as sRGB 0xAARRGGBB.</summary>
    public uint OutlineColor { get => _outlineColor; set { _outlineColor = value; _key = null; } }

    /// <summary>
    /// Where the typing caret stands (a character index in <see cref="Text"/>) while the text is being typed on the viewer (see <c>TextEditSession</c>), else -1.
    /// NOT saved: it only changes the picture, which then shows a caret.
    /// </summary>
    public int Caret { get => _caret; set { int v = value < 0 ? -1 : value; if (v != _caret) { _caret = v; _key = null; } } }

    /// <summary>
    /// The other end of the selected part of the text while it is being typed on the viewer (the caret is one end, this is the other), else -1. Nothing is selected
    /// when it is -1 or equal to <see cref="Caret"/>. NOT saved: it only changes the picture, which then shows the selection.
    /// </summary>
    public int SelectionAnchor { get => _anchor; set { int v = value < 0 ? -1 : value; if (v != _anchor) { _anchor = v; _key = null; } } }

    /// <summary>
    /// How far each letter has arrived or left at this moment (Typewriter, Rise, Pop ...), see <see cref="LetterAnimation"/>. NOT saved: it is what the Letters parameters of the clip's Text effect say at
    /// the frame being drawn (<see cref="TextStyling.Resolve"/>). Any change is another picture. While a mode is on, the picture is made roomier (letters travel outside the text's own box).
    /// </summary>
    public LetterAnimation Letters { get => _letters; set { LetterAnimation v = LetterAnimation.Create(value.Mode, value.Progress, value.Order, value.Overlap); if (v != _letters) { _letters = v; _key = null; } } }

    /// <summary>
    /// Word Sync: which word is being said at this moment and what the Word Sync effect does about it (highlight, pop ...), see <see cref="WordSyncState"/>. NOT saved: it is what the Word Sync parameters of the
    /// clip's Text effect and <see cref="WordTimes"/> say at the frame being drawn (<see cref="TextStyling.Resolve"/>). Any change is another picture; while a motion mode is on the picture is made roomier.
    /// </summary>
    public WordSyncState WordSync { get => _wordSync; set { WordSyncState v = WordSyncState.Create(value.Mode, value.Current, value.Age, value.Color, value.Strength); if (v != _wordSync) { _wordSync = v; _key = null; } } }

    /// <summary>
    /// When each word of the text is spoken, in seconds from the START of the text clip: one entry per word (runs of non-white-space) of <see cref="Text"/>, in reading order. Saved with the project.
    /// Made by the Transcribe panel when it creates caption clips from a transcript; empty for a text typed by hand, and ignored whenever the number of words no longer matches the text (the words are
    /// then spread evenly over the clip, see <see cref="TextWords.TimesFor"/>). The list is replaced as a whole, never edited.
    /// </summary>
    public IReadOnlyList<WordTime> WordTimes { get => _wordTimes; set { _wordTimes = value ?? Array.Empty<WordTime>(); _key = null; } }

    /// <summary>
    /// 3D text: how deep the solid behind the letters is, in pixels of the project's canvas (0 = flat). NOT saved with the asset: it is what the 3D Depth parameter of the clip's Text effect says at the frame
    /// being drawn (<see cref="TextStyling.Resolve"/>). Only a text clip switched to 3D shows it: the renderer draws real geometry (<c>TextRasterizer.GetExtrusion</c>).
    /// </summary>
    public double ExtrudeDepth { get => _extrudeDepth; set { _extrudeDepth = Math.Clamp(double.IsFinite(value) ? value : 0, 0, 500); _key = null; } }

    /// <summary>Colour of the side walls and the back of the 3D text as sRGB 0xAARRGGBB (the front is the letters' own colour). NOT saved, see <see cref="ExtrudeDepth"/>.</summary>
    public uint ExtrudeColor { get => _extrudeColor; set { _extrudeColor = value; _key = null; } }

    /// <summary>A soft drop shadow behind the letters.</summary>
    public bool Shadow { get => _shadow; set { _shadow = value; _key = null; } }

    /// <summary>Colour of the shadow as sRGB 0xAARRGGBB (straight alpha). Only used while <see cref="Shadow"/> is on.</summary>
    public uint ShadowColor { get => _shadowColor; set { _shadowColor = value; _key = null; } }

    /// <summary>How opaque the shadow is, 0..1 (multiplied with the colour's own alpha and the text's opacity).</summary>
    public double ShadowOpacity { get => _shadowOpacity; set { _shadowOpacity = Math.Clamp(double.IsFinite(value) ? value : 170.0 / 255.0, 0, 1); _key = null; } }

    /// <summary>How soft the shadow's edge is, in pixels of the project's canvas (the sigma of the blur; 0 = hard edge).</summary>
    public double ShadowBlur { get => _shadowBlur; set { _shadowBlur = Math.Clamp(double.IsFinite(value) ? value : 4, 0, 40); _key = null; } }

    /// <summary>How far the shadow is moved to the right (negative: left), in pixels of the project's canvas.</summary>
    public double ShadowOffsetX { get => _shadowX; set { _shadowX = Math.Clamp(double.IsFinite(value) ? value : 6, -500, 500); _key = null; } }

    /// <summary>How far the shadow is moved down (negative: up), in pixels of the project's canvas.</summary>
    public double ShadowOffsetY { get => _shadowY; set { _shadowY = Math.Clamp(double.IsFinite(value) ? value : 6, -500, 500); _key = null; } }

    /// <summary>How much bigger than the letters the shadow is (it grows evenly all around), in pixels of the project's canvas.</summary>
    public double ShadowSpread { get => _shadowSpread; set { _shadowSpread = Math.Clamp(double.IsFinite(value) ? value : 0, 0, 100); _key = null; } }

    /// <summary>A box behind the whole text (all lines), see <see cref="BackgroundExpand"/>, <see cref="BackgroundRadius"/>, <see cref="BackgroundSmoothness"/>.</summary>
    public bool Background { get => _background; set { _background = value; _key = null; } }

    /// <summary>Colour of the background box as sRGB 0xAARRGGBB (straight alpha).</summary>
    public uint BackgroundColor { get => _bgColor; set { _bgColor = value; _key = null; } }

    /// <summary>How opaque the background is, 0..1 (multiplied with the colour's own alpha and the text's opacity).</summary>
    public double BackgroundOpacity { get => _bgOpacity; set { _bgOpacity = Math.Clamp(double.IsFinite(value) ? value : 0.8, 0, 1); _key = null; } }

    /// <summary>How far the box reaches beyond the text on every side, in pixels of the project's canvas.</summary>
    public double BackgroundExpand { get => _bgExpand; set { _bgExpand = Math.Clamp(double.IsFinite(value) ? value : 16, 0, 300); _key = null; } }

    /// <summary>Radius of the box's rounded corners, in pixels of the project's canvas (never more than half of the box's shorter side).</summary>
    public double BackgroundRadius { get => _bgRadius; set { _bgRadius = Math.Clamp(double.IsFinite(value) ? value : 12, 0, 300); _key = null; } }

    /// <summary>How soft the box's edge is, in pixels of the project's canvas (the sigma of the blur; 0 = a crisp edge).</summary>
    public double BackgroundSmoothness { get => _bgSmooth; set { _bgSmooth = Math.Clamp(double.IsFinite(value) ? value : 0, 0, 50); _key = null; } }

    /// <summary>
    /// Identifies WHAT this text looks like (every field above). Same fields = same key = same picture on disk; any change = a new key. Stable across runs, so
    /// pictures from an earlier run are reused. The viewers hash it into their frame signature.
    /// </summary>
    public string RenderKey => _key ??= ComputeKey();

    /// <summary>
    /// Like <see cref="RenderKey"/> but WITHOUT the colours (and without caret / selection): the name of the text's coverage mask (see <c>TextRasterizer.TryGetMaskImage</c>), which is the same
    /// picture whatever colour the letters have, so an animated colour never draws a new picture: the GPU colours the mask every frame.
    /// </summary>
    public string MaskKey
    {
        get
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string s = string.Join('\u001f',
                _text, _fontFamily, _fontSize.ToString("R", inv), _bold ? "1" : "0", _italic ? "1" : "0", ((int)_align).ToString(inv),
                _lineSpacing.ToString("R", inv), _outlineWidth.ToString("R", inv), _shadow ? "1" : "0", "mask1") + (_letters.IsOn ? "\u001fL" + (int)_letters.Mode : string.Empty)
                + (_wordSync.IsOn ? "\u001fW" + (int)_wordSync.Mode : string.Empty) // (the motion modes make the picture roomier)
                + (_shadow ? "\u001fS" + string.Join(':', _shadowBlur.ToString("R", inv), _shadowX.ToString("R", inv), _shadowY.ToString("R", inv), _shadowSpread.ToString("R", inv)) : string.Empty)
                + (_background ? "\u001fB" + string.Join(':', _bgExpand.ToString("R", inv), _bgSmooth.ToString("R", inv)) : string.Empty) // (the box makes the picture bigger)
                + (_spansLayoutKey.Length > 0 ? "\u001fP" + _spansLayoutKey : string.Empty); // (only what changes the layout: colours of the parts are applied when drawing)
            return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)), 0, 10).ToLowerInvariant();
        }
    }

    private string ComputeKey()
    {
        string s = string.Join('\u001f',
            _text, _fontFamily,
            _fontSize.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            _bold ? "1" : "0", _italic ? "1" : "0", ((int)_align).ToString(System.Globalization.CultureInfo.InvariantCulture),
            _lineSpacing.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            _color.ToString("X8"),
            _outlineWidth.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            _outlineColor.ToString("X8"),
            _shadow ? "1" : "0",
            _caret >= 0 ? "c" + _caret.ToString(System.Globalization.CultureInfo.InvariantCulture) + (_anchor >= 0 && _anchor != _caret ? "s" + _anchor.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty) : "-",
            "v4") // bump when the rasterizer's drawing changes, so old pictures are not reused
            + (_letters.IsOn ? "\u001fL" + ((int)_letters.Mode).ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + _letters.Progress.ToString("R", System.Globalization.CultureInfo.InvariantCulture)
                + ":" + ((int)_letters.Order).ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + _letters.Overlap.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : string.Empty)
            + (_wordSync.IsOn ? "\u001fW" + ((int)_wordSync.Mode).ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + _wordSync.Current.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ":" + _wordSync.Age.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + ":" + _wordSync.Strength.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : string.Empty)
            + (_shadow ? "\u001fS" + string.Join(':', _shadowColor.ToString("X8"), _shadowOpacity.ToString("R", System.Globalization.CultureInfo.InvariantCulture), _shadowBlur.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                _shadowX.ToString("R", System.Globalization.CultureInfo.InvariantCulture), _shadowY.ToString("R", System.Globalization.CultureInfo.InvariantCulture), _shadowSpread.ToString("R", System.Globalization.CultureInfo.InvariantCulture)) : string.Empty)
            + (_background ? "\u001fB" + string.Join(':', _bgColor.ToString("X8"), _bgOpacity.ToString("R", System.Globalization.CultureInfo.InvariantCulture), _bgExpand.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                _bgRadius.ToString("R", System.Globalization.CultureInfo.InvariantCulture), _bgSmooth.ToString("R", System.Globalization.CultureInfo.InvariantCulture)) : string.Empty)
            + (_extrudeDepth > 0 ? "\u001fX" + _extrudeDepth.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + ":" + _extrudeColor.ToString("X8") : string.Empty)
            + (_spansKey.Length > 0 ? "\u001fP" + _spansKey : string.Empty)
            + (_holdEnd > _holdStart ? "\u001fH" + _holdStart.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + _holdEnd.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty);
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(s));
        return Convert.ToHexString(hash, 0, 10).ToLowerInvariant();
    }

    /// <summary>A new, unadded text asset that looks and reads like this one (same name; the caller names it and adds it to the pool).</summary>
    public TextAsset Duplicate()
    {
        var copy = new TextAsset
        {
            Name = Name,
            Text = Text,
            FontFamily = FontFamily,
            FontSize = FontSize,
            Bold = Bold,
            Italic = Italic,
            Align = Align,
            LineSpacing = LineSpacing,
            Color = Color,
            OutlineWidth = OutlineWidth,
            OutlineColor = OutlineColor,
            Shadow = Shadow,
            ShadowColor = ShadowColor,
            ShadowOpacity = ShadowOpacity,
            ShadowBlur = ShadowBlur,
            ShadowOffsetX = ShadowOffsetX,
            ShadowOffsetY = ShadowOffsetY,
            ShadowSpread = ShadowSpread,
            Background = Background,
            BackgroundColor = BackgroundColor,
            BackgroundOpacity = BackgroundOpacity,
            BackgroundExpand = BackgroundExpand,
            BackgroundRadius = BackgroundRadius,
            BackgroundSmoothness = BackgroundSmoothness,
            WordTimes = WordTimes,
        };
        copy.CopySpansFrom(this);
        return copy;
    }

    /// <summary>A short name for a text: its first line, shortened. What the asset and its clips are called until the user renames them.</summary>
    public static string NameFor(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "Text";

        string first = text.Replace("\r", string.Empty).Split('\n')[0].Trim();
        if (first.Length == 0)
            return "Text";
        return first.Length <= 28 ? first : first[..27] + "…";
    }

    /// <summary>True when the asset's name is one this class made (the default "Text", "Text 2" ... or the name made from a text), so editing the text may rename it. A name the user typed is left alone.</summary>
    public bool NameIsAutomatic(string? previousText)
    {
        if (string.IsNullOrEmpty(Name) || string.Equals(Name, NameFor(previousText), StringComparison.Ordinal))
            return true;
        if (!Name.StartsWith("Text", StringComparison.Ordinal))
            return false;
        string rest = Name[4..].Trim();
        return rest.Length == 0 || int.TryParse(rest, out _);
    }
}
