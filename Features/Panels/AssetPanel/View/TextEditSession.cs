namespace SparkyEdit.AssetPanel;

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using System;
using System.Threading.Tasks;

/// <summary>
/// Typing a text directly on the picture of the viewer. <see cref="Begin"/> puts a caret in the text (drawn in the picture by the text rasterizer, see <see cref="TextAsset.Caret"/>);
/// from then on the viewer hands every key to <see cref="HandleKey"/> and every press / drag on the text to <see cref="Place"/> / <see cref="Extend"/>:
/// a press puts the caret there, a drag selects, a double click selects a word. Letters replace the selection, Backspace / Delete / Enter / arrows / Home / End work as in any
/// editor (Shift extends the selection), Ctrl+A selects all, Ctrl+C / Ctrl+X / Ctrl+V copy / cut / paste, Ctrl+Backspace / Ctrl+Delete delete a word, Ctrl+Left / Right move by words, a triple click selects the line. Esc (or a click on anything else, see <see cref="End"/>) finishes.
/// Everything that is typed changes the asset, so every clip that plays it changes with it, and the Text card of the Effect Controls panel follows.
/// </summary>
public static class TextEditSession
{
    private static TopLevel? s_top;

    public static TextAsset? Asset { get; private set; }

    public static bool IsActive => Asset != null;

    /// <summary>Puts the caret at the end of <paramref name="asset"/>'s text and sends the keyboard to the viewer. <paramref name="top"/>: the window whose focused field (if any) must let go of the keys.</summary>
    public static void Begin(TextAsset asset, TopLevel? top = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (!ReferenceEquals(Asset, asset))
            End();

        Asset = asset;
        s_top = top;
        TextStyleTarget.Clear(); // a new typing: whatever was marked before is not the target any more
        string text = Normalize(asset.Text);
        if (text != asset.Text)
            asset.Text = text;
        asset.SelectionAnchor = -1;
        asset.Caret = text.Length;

        top?.Focus(); // the window itself takes the keyboard: a focused text box lets go of it
        SparkyContext.FocusedPanel = AppPanel.Viewport;
    }

    /// <summary>Takes the caret and the selection out of the picture again.</summary>
    public static void End()
    {
        TextAsset? asset = Asset;
        if (asset == null)
            return;

        // The selected letters stay marked (dimmed) after the typing ends: the Text Style panel changes exactly those
        int from = -1, to = -1;
        if (asset.Caret >= 0 && asset.SelectionAnchor >= 0 && asset.SelectionAnchor != asset.Caret)
        {
            from = Math.Min(asset.Caret, asset.SelectionAnchor);
            to = Math.Max(asset.Caret, asset.SelectionAnchor);
        }

        Asset = null;
        s_top = null;
        asset.SelectionAnchor = -1;
        asset.Caret = -1;
        TextStyleTarget.Hold(asset, from, to);
    }

    private static string Normalize(string? text) => (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');

    // ---------------------------------------------------------------- mouse

    /// <summary>A press on the text: the caret goes to <paramref name="index"/>, and the selection starts there (or, with <paramref name="extend"/> = Shift, grows from where the caret was).</summary>
    public static void Place(int index, bool extend)
    {
        if (Asset is not { } asset)
            return;

        int length = Normalize(asset.Text).Length;
        index = Math.Clamp(index, 0, length);
        if (extend)
        {
            if (asset.SelectionAnchor < 0)
                asset.SelectionAnchor = Math.Clamp(asset.Caret, 0, length);
        }
        else
        {
            asset.SelectionAnchor = index;
        }
        asset.Caret = index;
        Warm();
    }

    /// <summary>The mouse moved with the button down: the end of the selection follows it.</summary>
    public static void Extend(int index)
    {
        if (Asset is not { } asset)
            return;

        asset.Caret = Math.Clamp(index, 0, Normalize(asset.Text).Length);
        Warm();
    }

    /// <summary>A double click: the word around <paramref name="index"/> is selected.</summary>
    public static void SelectWord(int index)
    {
        if (Asset is not { } asset)
            return;

        string text = Normalize(asset.Text);
        if (text.Length == 0)
            return;

        int i = Math.Clamp(index, 0, text.Length - 1);
        if (!IsWordChar(text[i]) && i > 0 && IsWordChar(text[i - 1]))
            i--; // the mouse is right behind a word: that word

        int start = i;
        int end = i + 1; // a space or a sign: just that one
        if (IsWordChar(text[i]))
        {
            while (start > 0 && IsWordChar(text[start - 1]))
                start--;
            while (end < text.Length && IsWordChar(text[end]))
                end++;
        }
        else if (text[i] == '\n')
        {
            end = i; // a line break: nothing to select
        }

        asset.SelectionAnchor = start;
        asset.Caret = end;
        Warm();
    }

    /// <summary>A triple click: the whole line around <paramref name="index"/> is selected.</summary>
    public static void SelectLine(int index)
    {
        if (Asset is not { } asset)
            return;

        string text = Normalize(asset.Text);
        index = Math.Clamp(index, 0, text.Length);
        asset.SelectionAnchor = LineStart(text, index);
        asset.Caret = LineEnd(text, index);
        Warm();
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark;

    private static bool IsBlank(char c) => c != '\n' && char.IsWhiteSpace(c);

    /// <summary>Where Ctrl+Left / Ctrl+Backspace go: the start of the word before <paramref name="caret"/> (a line break counts as a stop of its own).</summary>
    private static int PreviousWord(string text, int caret)
    {
        int i = Math.Clamp(caret, 0, text.Length);
        while (i > 0 && IsBlank(text[i - 1]))
            i--;
        if (i > 0 && text[i - 1] == '\n')
            return i - 1;
        if (i > 0 && IsWordChar(text[i - 1]))
        {
            while (i > 0 && IsWordChar(text[i - 1]))
                i--;
        }
        else
        {
            while (i > 0 && !IsWordChar(text[i - 1]) && !char.IsWhiteSpace(text[i - 1]))
                i--; // a run of signs
        }
        return i;
    }

    /// <summary>Where Ctrl+Right / Ctrl+Delete go: the start of the next word after <paramref name="caret"/>.</summary>
    private static int NextWord(string text, int caret)
    {
        int i = Math.Clamp(caret, 0, text.Length);
        if (i < text.Length && text[i] == '\n')
            return i + 1;
        if (i < text.Length && IsWordChar(text[i]))
        {
            while (i < text.Length && IsWordChar(text[i]))
                i++;
        }
        else
        {
            while (i < text.Length && !IsWordChar(text[i]) && !char.IsWhiteSpace(text[i]))
                i++;
        }
        while (i < text.Length && IsBlank(text[i]))
            i++;
        return i;
    }

    /// <summary>Ctrl+V: the clipboard's text replaces the selection (or goes in at the caret).</summary>
    private static async Task PasteAsync(TextAsset asset)
    {
        IClipboard? clipboard = s_top?.Clipboard;
        if (clipboard == null)
            return;

        string? clip = await clipboard.TryGetTextAsync();
        if (string.IsNullOrEmpty(clip) || !ReferenceEquals(Asset, asset))
            return;

        string text = Normalize(asset.Text);
        int caret = Math.Clamp(asset.Caret, 0, text.Length);
        int anchor = asset.SelectionAnchor >= 0 ? Math.Clamp(asset.SelectionAnchor, 0, text.Length) : caret;
        Replace(asset, text, Math.Min(anchor, caret), Math.Max(anchor, caret), Normalize(clip));
        Warm();
    }

    // ---------------------------------------------------------------- keys

    private static bool HasSelection(TextAsset asset) => asset.SelectionAnchor >= 0 && asset.SelectionAnchor != asset.Caret;

    /// <summary>Draws the picture of the text as it is now and starts loading it into the viewer, so it is there (or nearly) by the time the viewer asks for it.</summary>
    private static void Warm()
    {
        if (Asset is { } asset) _ = TextRasterizer.BuildGpuLayout(asset); // prebuilds GPU quad layout in memory (microseconds, no disk IO)

    }

    /// <summary>Handles a key while a text is being typed. False when nothing is being typed or the key belongs to the application (other Ctrl / Alt shortcuts).</summary>
    public static bool HandleKey(KeyEventArgs e)
    {
        bool handled = HandleKeyCore(e);
        if (handled)
            Warm();
        return handled;
    }

    private static bool HandleKeyCore(KeyEventArgs e)
    {
        if (Asset is not { } asset)
            return false;

        if ((e.KeyModifiers & (KeyModifiers.Alt | KeyModifiers.Meta)) != 0)
            return false;

        string text = Normalize(asset.Text);
        int caret = Math.Clamp(asset.Caret, 0, text.Length);
        int anchor = asset.SelectionAnchor >= 0 ? Math.Clamp(asset.SelectionAnchor, 0, text.Length) : -1;
        bool selection = anchor >= 0 && anchor != caret;
        int selStart = selection ? Math.Min(anchor, caret) : caret;
        int selEnd = selection ? Math.Max(anchor, caret) : caret;
        bool shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;

        if ((e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            switch (e.Key)
            {
                case Key.A:
                    asset.SelectionAnchor = 0;
                    asset.Caret = text.Length;
                    return true;
                case Key.C:
                case Key.X:
                    if (selection)
                    {
                        _ = s_top?.Clipboard?.SetTextAsync(text.Substring(selStart, selEnd - selStart));
                        if (e.Key == Key.X)
                            Replace(asset, text, selStart, selEnd, string.Empty);
                    }
                    return true;
                case Key.V:
                    _ = PasteAsync(asset);
                    return true;
                case Key.Back:
                case Key.Delete:
                {
                    // Ctrl+Backspace / Ctrl+Delete: the word before / after the caret (a selection is deleted as it is)
                    int from = selStart, to = selEnd;
                    if (!selection)
                    {
                        if (e.Key == Key.Back)
                            from = PreviousWord(text, caret);
                        else
                            to = NextWord(text, caret);
                    }
                    if (to > from)
                        Replace(asset, text, from, to, string.Empty);
                    return true;
                }
                case Key.Left:
                case Key.Right:
                case Key.Home:
                case Key.End:
                {
                    int target = e.Key switch
                    {
                        Key.Left => PreviousWord(text, caret),
                        Key.Right => NextWord(text, caret),
                        Key.Home => 0,
                        _ => text.Length,
                    };
                    asset.SelectionAnchor = shift ? (anchor >= 0 ? anchor : caret) : -1;
                    asset.Caret = target;
                    return true;
                }
                default:
                    return false; // undo, play ...: the application's
            }
        }

        string? insert = null; // text that replaces the selection (or goes in at the caret)
        bool delete = false;
        bool moved = false;
        int newCaret = caret;

        switch (e.Key)
        {
            case Key.Escape:
                End();
                return true;

            case Key.Left:
                newCaret = selection && !shift ? selStart : TextRasterizer.MoveHorizontal(asset, caret, -1); // follows the screen: in Arabic text "left" is forward
                moved = true;
                break;

            case Key.Right:
                newCaret = selection && !shift ? selEnd : TextRasterizer.MoveHorizontal(asset, caret, 1);
                moved = true;
                break;

            case Key.Home:
                newCaret = LineStart(text, caret);
                moved = true;
                break;

            case Key.End:
                newCaret = LineEnd(text, caret);
                moved = true;
                break;

            case Key.Up:
            case Key.Down:
                newCaret = TextRasterizer.MoveVertical(asset, caret, e.Key == Key.Up ? -1 : 1);
                moved = true;
                break;

            case Key.Back:
                if (selection)
                    delete = true;
                else if (caret > 0)
                {
                    int from = caret - 1;
                    while (from > 0 && char.IsLowSurrogate(text[from])) // a letter outside the BMP is two units
                        from--;
                    selStart = from;
                    selEnd = caret;
                    delete = true;
                }
                break;

            case Key.Delete:
                if (selection)
                    delete = true;
                else if (caret < text.Length)
                {
                    int to = caret + 1;
                    if (char.IsHighSurrogate(text[caret]) && to < text.Length && char.IsLowSurrogate(text[to]))
                        to++;
                    selStart = caret;
                    selEnd = to;
                    delete = true;
                }
                break;

            case Key.Enter: // (Key.Return is the same value)
                insert = "\n";
                break;

            default:
            {
                string? typed = e.KeySymbol;
                if (string.IsNullOrEmpty(typed) && e.Key == Key.Space)
                    typed = " ";
                if (!string.IsNullOrEmpty(typed) && !char.IsControl(typed[0]))
                    insert = typed;
                break; // a key that types nothing (Shift, Tab, F-keys...) is swallowed: it must not toggle the viewer's controls meanwhile
            }
        }

        if (moved)
        {
            if (shift)
                asset.SelectionAnchor = anchor >= 0 ? anchor : caret;
            else
                asset.SelectionAnchor = -1;
            asset.Caret = newCaret;
        }
        else if (delete)
        {
            Replace(asset, text, selStart, selEnd, string.Empty);
        }
        else if (insert != null)
        {
            Replace(asset, text, selStart, selEnd, insert); // selStart == selEnd == caret without a selection
        }

        return true;
    }

    /// <summary>Replaces text[start..end] by <paramref name="insert"/>, puts the caret behind it and drops the selection.</summary>
    private static void Replace(TextAsset asset, string text, int start, int end, string insert)
    {
        string previous = asset.Text;
        bool automatic = asset.NameIsAutomatic(previous);
        string newText = text.Remove(start, end - start).Insert(start, insert);
        asset.ReplaceText(start, end, insert); // (keeps the looks of the parts of the text on their letters)
        if (automatic)
            asset.Name = TextAsset.NameFor(newText);
        asset.SelectionAnchor = -1;
        asset.Caret = start + insert.Length;
        Core.Instance.NotifyTextChanged(asset); // unsaved + the Text card of the Effect Controls panel follows
    }

    private static int LineStart(string text, int caret)
    {
        int i = Math.Clamp(caret, 0, text.Length);
        while (i > 0 && text[i - 1] != '\n')
            i--;
        return i;
    }

    private static int LineEnd(string text, int caret)
    {
        int i = Math.Clamp(caret, 0, text.Length);
        while (i < text.Length && text[i] != '\n')
            i++;
        return i;
    }
}
