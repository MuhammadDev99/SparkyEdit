namespace SparkyEdit.AssetPanel;

using System;

/// <summary>How the letters of a text arrive (progress going 0 -> 100%) or leave (100 -> 0%). Names are part of the project file as indices: never reorder, only add.</summary>
public enum LetterMode
{
    Off,
    Typewriter,
    Fade,
    Rise,
    Drop,
    Pop,
    Zoom,
    Flip,
    Slide,
    Bounce,
    Elastic,
    Wave,
    Grow,
    Stretch,
    Scatter,
    Spiral,
    Glitch,
    Flap,
}

/// <summary>In which order the letters take their turn. The order is the order of READING (an Arabic or Hebrew line starts on its right).</summary>
public enum LetterOrder
{
    Forward,
    Backward,
    CenterOut,
    EdgesIn,
    Random,
    // Word by word: all the letters of a word take their turn together, the words follow in the order named (Forward = reading order ...). Added after the letter orders: the names are file indices.
    Words,
    WordsBackward,
    WordsCenterOut,
    WordsRandom,
}

/// <summary>
/// The per-letter animation of a <see cref="TextAsset"/> at one moment: what the Letters parameters of the clip's Text effect say at that frame (see <see cref="TextStyling.Resolve"/>).
/// Render-only, never saved. <see cref="Progress"/> is how far the whole text has arrived (0 = no letter yet, 1 = all of them), <see cref="Overlap"/> how much the letters' turns overlap
/// (0 = one letter after the other, 1 = all at once; a Typewriter has no turns, a letter is simply there or not). Always built with <see cref="Create"/>, which keeps the values in range
/// and makes every "off" the same value, so equal looks are equal keys.
/// </summary>
public readonly record struct LetterAnimation(LetterMode Mode, double Progress, LetterOrder Order, double Overlap)
{
    public bool IsOn => Mode != LetterMode.Off;

    public static LetterAnimation Create(LetterMode mode, double progress, LetterOrder order, double overlap)
    {
        if (!Enum.IsDefined(mode) || mode == LetterMode.Off)
            return default;

        return new LetterAnimation(
            mode,
            Math.Round(Math.Clamp(double.IsFinite(progress) ? progress : 1.0, 0.0, 1.0) * 1000.0) / 1000.0,
            Enum.IsDefined(order) ? order : LetterOrder.Forward,
            Math.Round(Math.Clamp(double.IsFinite(overlap) ? overlap : 0.5, 0.0, 1.0) * 100.0) / 100.0);
    }
}

/// <summary>
/// The motion of each letter for a <see cref="LetterAnimation"/>: the ONE place that knows what "Rise" or "Pop" does, used by the renderer (<c>TextRasterizer</c>) and by the cards of the
/// Text Effects panel, so a card shows what the clip will do. Offsets are in the same pixels as <c>px</c> (the font size the caller works in); y points down.
/// </summary>
public static class LetterMotion
{
    /// <summary>What one letter does: <see cref="Alpha"/> multiplies its opacity, <see cref="Dx"/> / <see cref="Dy"/> move it, <see cref="Sx"/> / <see cref="Sy"/> scale it around its own centre. <see cref="Identity"/> = untouched.</summary>
    public readonly record struct State(float Alpha, float Dx, float Dy, float Sx, float Sy)
    {
        public static State Identity { get; } = new(1f, 0f, 0f, 1f, 1f);

        public bool IsIdentity => Alpha >= 1f && Dx == 0f && Dy == 0f && Sx == 1f && Sy == 1f;
    }

    /// <summary>How far a letter can stray from its place while it arrives, as a multiple of the font size: the text's picture is made this much roomier (see <c>TextRasterizer</c>) so nothing is cut off.</summary>
    public static float RoomFactor(LetterMode mode) => mode switch
    {
        LetterMode.Rise => 0.8f,
        LetterMode.Drop => 1.1f,
        LetterMode.Zoom => 0.9f,
        LetterMode.Slide => 1.2f,
        LetterMode.Pop => 0.15f,
        LetterMode.Bounce => 1.3f,
        LetterMode.Elastic => 0.45f,
        LetterMode.Wave => 0.6f,
        LetterMode.Grow => 0.1f,
        LetterMode.Stretch => 1.0f,
        LetterMode.Scatter => 1.6f,
        LetterMode.Spiral => 1.5f,
        LetterMode.Glitch => 0.4f,
        LetterMode.Flap => 0.3f,
        _ => 0f,
    };

    /// <summary>The state of each of <paramref name="count"/> letters (index = place in reading order, spaces count). <paramref name="ascent"/> is the height of the letters above the baseline.</summary>
    /// <summary>True for the orders that move a whole word at a time.</summary>
    public static bool IsWordOrder(LetterOrder order) => order >= LetterOrder.Words;

    /// <summary>The order of the letters / words that an order stands for (Words -> Forward ...).</summary>
    private static LetterOrder BaseOrder(LetterOrder order) => order switch
    {
        LetterOrder.Words => LetterOrder.Forward,
        LetterOrder.WordsBackward => LetterOrder.Backward,
        LetterOrder.WordsCenterOut => LetterOrder.CenterOut,
        LetterOrder.WordsRandom => LetterOrder.Random,
        _ => order,
    };

    /// <summary>Which word each place (letter in reading order, spaces count, line breaks do not) belongs to: spaces stay with the word before them. Null when neither the letter animation (word by word) nor Word Sync needs the words.</summary>
    public static int[]? WordsOf(TextAsset asset)
    {
        if (!(asset.Letters.IsOn && IsWordOrder(asset.Letters.Order)) && !asset.WordSync.IsOn)
            return null;

        string text = TextSpans.NormalizeText(asset.Text).Replace("\n", string.Empty);
        var ids = new int[text.Length];
        int word = -1;
        bool inWord = false;
        for (int i = 0; i < text.Length; i++)
        {
            bool space = char.IsWhiteSpace(text[i]);
            if (!space && !inWord)
                word++;
            inWord = !space;
            ids[i] = Math.Max(0, word);
        }
        return ids;
    }

    public static State[] Compute(LetterAnimation animation, int count, float px, float ascent, int[]? words = null)
    {
        var states = new State[Math.Max(0, count)];
        if (count <= 0)
            return states;
        if (!animation.IsOn)
        {
            Array.Fill(states, State.Identity);
            return states;
        }

        int units = count; // the things that take turns: letters, or words
        int[]? unitOf = null;
        int[] place;
        if (IsWordOrder(animation.Order) && words is { Length: > 0 })
        {
            int n = 0;
            foreach (int id in words)
                n = Math.Max(n, id + 1);
            units = Math.Max(1, n);
            int[] wordPlace = Places(BaseOrder(animation.Order), units);
            unitOf = new int[count];
            place = new int[count];
            for (int i = 0; i < count; i++)
            {
                unitOf[i] = Math.Clamp(words[Math.Min(i, words.Length - 1)], 0, units - 1);
                place[i] = wordPlace[unitOf[i]];
            }
        }
        else
            place = Places(BaseOrder(animation.Order), count);

        if (animation.Mode == LetterMode.Typewriter)
        {
            // Hard cuts: the first (Progress x count) letters of the order are there, the rest are not
            int shown = (int)Math.Floor((animation.Progress * units) + 1e-6);
            for (int i = 0; i < count; i++)
                states[i] = place[i] < shown ? State.Identity : new State(0f, 0f, 0f, 1f, 1f);
            return states;
        }

        // Each letter has its own turn of length w (the fraction of the whole progress); the turns are spread so the last one ends exactly at Progress = 1
        double w = 0.02 + (0.98 * animation.Overlap);
        for (int i = 0; i < count; i++)
        {
            double start = place[i] / (double)units * (1.0 - w);
            double local = Math.Clamp((animation.Progress - start) / w, 0.0, 1.0);
            states[i] = One(animation.Mode, (float)local, px, ascent, unitOf?[i] ?? i);
        }
        return states;
    }

    // ---------------------------------------------------------------- Word Sync: the motion of each word at the moment it is spoken

    /// <summary>How far a word can stray from its place under Word Sync, as a multiple of the font size (at the strongest setting): the text's picture is made this much roomier, like <see cref="RoomFactor(LetterMode)"/>.</summary>
    public static float RoomFactor(WordSyncMode mode) => mode switch
    {
        WordSyncMode.Pop => 0.4f,
        WordSyncMode.Bounce => 1.1f,
        WordSyncMode.Reveal => 0.2f,
        _ => 0f,
    };

    /// <summary>The Word Sync strength as a factor (100% = 1), never more than 2: <see cref="RoomFactor(WordSyncMode)"/> is worked out for that.</summary>
    private static float Amount(WordSyncState sync) => MathF.Min(2f, (float)(sync.Strength / 100.0));

    /// <summary>
    /// The state of each of <paramref name="count"/> letters (index = place in reading order, spaces count) for a Word Sync at one moment: every letter of a word does what its word does.
    /// <paramref name="words"/> says which word each place belongs to (see <see cref="WordsOf"/>); without it nothing moves.
    /// </summary>
    public static State[] ComputeWords(WordSyncState sync, int count, float ascent, int[]? words)
    {
        var states = new State[Math.Max(0, count)];
        Array.Fill(states, State.Identity);
        if (!sync.IsOn || count <= 0 || words is not { Length: > 0 })
            return states;

        float amount = Amount(sync);
        float age = (float)sync.Age;
        for (int i = 0; i < count; i++)
        {
            int word = words[Math.Min(i, words.Length - 1)];
            states[i] = OneWord(sync.Mode, word == sync.Current, word > sync.Current, age, amount, ascent);
        }
        return states;
    }

    /// <summary>What a letter does for the word it belongs to: <paramref name="current"/> = that word is being said, <paramref name="upcoming"/> = it has not been said yet (neither = already said).</summary>
    private static State OneWord(WordSyncMode mode, bool current, bool upcoming, float age, float amount, float ascent)
    {
        switch (mode)
        {
            case WordSyncMode.Pop:
            {
                if (!current)
                    return State.Identity;
                // quick swell to the peak at 30% of the word, then it settles back; exactly 1 at the end of the word
                float bump = age < 0.3f ? EaseOutCubic(age / 0.3f) : 1f - SmoothStep((age - 0.3f) / 0.7f);
                float s = 1f + (0.35f * amount * bump);
                return new State(1f, 0f, 0f, s, s);
            }
            case WordSyncMode.Bounce:
            {
                if (!current)
                    return State.Identity;
                float h = 4f * age * (1f - age); // a parabola: up and down once over the word
                return new State(1f, 0f, -h * ascent * 0.5f * amount, 1f, 1f + (0.08f * h * amount));
            }
            case WordSyncMode.Focus:
            {
                float floor = Math.Clamp(1f - (0.7f * amount), 0.05f, 1f);
                return current ? State.Identity : new State(floor, 0f, 0f, 1f, 1f);
            }
            case WordSyncMode.Reveal:
            {
                if (upcoming)
                    return new State(0f, 0f, 0f, 1f, 1f);
                if (!current)
                    return State.Identity;
                const float c1 = 1.70158f, c3 = c1 + 1f;
                float t = MathF.Min(1f, age * 4f); // pops in during the first quarter of the word
                float u = t - 1f;
                float s = t >= 1f ? 1f : MathF.Max(0.02f, 1f + (c3 * u * u * u) + (c1 * u * u));
                return new State(MathF.Min(1f, t * 4f), 0f, 0f, s, s);
            }
            default:
                return State.Identity; // Highlight and Karaoke only change the colour (see TextWords.Tinted)
        }
    }

    private static float EaseOutCubic(float x) => 1f - MathF.Pow(1f - Math.Clamp(x, 0f, 1f), 3f);

    private static float SmoothStep(float x)
    {
        x = Math.Clamp(x, 0f, 1f);
        return x * x * (3f - (2f * x));
    }

    /// <summary>
    /// The state of every letter of <paramref name="asset"/> at this moment: its letter animation and its Word Sync together (alphas and scales multiply, moves add).
    /// An empty array when neither is on (every letter is untouched).
    /// </summary>
    public static State[] ComputeFor(TextAsset asset, int count, float px, float ascent, int[]? words)
    {
        State[]? letters = asset.Letters.IsOn ? Compute(asset.Letters, count, px, ascent, words) : null;
        if (!asset.WordSync.IsOn)
            return letters ?? Array.Empty<State>();

        State[] sync = ComputeWords(asset.WordSync, count, ascent, words);
        if (letters == null)
            return sync;

        for (int i = 0; i < letters.Length && i < sync.Length; i++)
        {
            State a = letters[i], b = sync[i];
            letters[i] = new State(a.Alpha * b.Alpha, a.Dx + b.Dx, a.Dy + b.Dy, a.Sx * b.Sx, a.Sy * b.Sy);
        }
        return letters;
    }

    private static State One(LetterMode mode, float t, float px, float ascent, int letter)
    {
        float e = 1f - MathF.Pow(1f - t, 3f); // ease out
        switch (mode)
        {
            case LetterMode.Fade:
                return new State(t, 0f, 0f, 1f, 1f);
            case LetterMode.Rise:
                return new State(t, 0f, (1f - e) * ascent * 0.8f, 1f, 1f);
            case LetterMode.Drop:
                return new State(MathF.Min(1f, t * 3f), 0f, -(1f - e) * ascent * 1.1f, 1f, 1f);
            case LetterMode.Pop:
            {
                const float c1 = 1.70158f, c3 = c1 + 1f;
                float u = t - 1f;
                float s = t >= 1f ? 1f : 1f + (c3 * u * u * u) + (c1 * u * u); // ease out back: overshoots a little, then settles
                s = MathF.Max(0.02f, s);
                return new State(MathF.Min(1f, t * 4f), 0f, 0f, s, s);
            }
            case LetterMode.Zoom:
            {
                float s = 1f + ((1f - e) * 1.6f);
                return new State(t, 0f, 0f, s, s);
            }
            case LetterMode.Flip:
                return new State(MathF.Min(1f, t * 3f), 0f, 0f, MathF.Max(0.02f, e), 1f);
            case LetterMode.Slide:
                return new State(t, -(1f - e) * px * 1.2f, 0f, 1f, 1f);

            // The modes below start invisible (Alpha 0 at t = 0) and are EXACTLY Identity at t = 1 (the renderer tests that with ==), so a reveal driven back to 0 (a departure) is the same motion backwards.
            case LetterMode.Bounce:
                return new State(MathF.Min(1f, t * 6f), 0f, -(1f - BounceOut(t)) * ascent * 1.2f, 1f, 1f); // falls and bounces on the baseline
            case LetterMode.Elastic:
            {
                float s = MathF.Max(0.02f, ElasticOut(t)); // springs up, overshoots, rings into its size
                return new State(MathF.Min(1f, t * 5f), 0f, 0f, s, s);
            }
            case LetterMode.Wave:
                return new State(t, 0f, (1f - e) * ascent * 0.55f * MathF.Sin((letter * 0.9f) + (t * 9f)), 1f, 1f); // a travelling sine that dies down
            case LetterMode.Grow:
            {
                float sy = MathF.Max(0.02f, e); // grows up from the baseline
                return new State(MathF.Min(1f, t * 4f), 0f, (1f - sy) * ascent * 0.5f, 1f - (0.3f * (1f - e)), sy);
            }
            case LetterMode.Stretch:
            {
                float k = 1f - ElasticOut(t); // rubber: tall and thin, snaps to size, squashes a little
                return new State(MathF.Min(1f, t * 5f), 0f, 0f, MathF.Max(0.05f, 1f - (k * 0.7f)), MathF.Max(0.05f, 1f + (k * 1.6f)));
            }
            case LetterMode.Scatter:
            {
                float angle = Hash01(letter, 1) * MathF.Tau; // flies in from its own random direction
                float reach = px * 1.4f * (0.6f + (0.4f * Hash01(letter, 2))) * (1f - e);
                return new State(MathF.Min(1f, t * 3f), MathF.Cos(angle) * reach, MathF.Sin(angle) * reach, 1f, 1f);
            }
            case LetterMode.Spiral:
            {
                float radius = px * 1.3f * (1f - e); // orbits in
                float angle = (letter * 0.7f) + ((1f - e) * 5f);
                return new State(MathF.Min(1f, t * 3f), MathF.Cos(angle) * radius, MathF.Sin(angle) * radius, 1f, 1f);
            }
            case LetterMode.Glitch:
            {
                if (t <= 0f)
                    return new State(0f, 0f, 0f, 1f, 1f);
                int step = (int)MathF.Floor(t * 12f); // blinks and jitters in twelve steps, locks in place at 85%
                float calm = 1f - t;
                float on = t >= 0.85f || Hash01(letter, 100 + step) < 0.55f ? 1f : 0f;
                return new State(on,
                    (Hash01(letter, 200 + step) - 0.5f) * 2f * px * 0.3f * calm,
                    (Hash01(letter, 300 + step) - 0.5f) * 2f * px * 0.1f * calm,
                    1f + ((Hash01(letter, 400 + step) - 0.5f) * 0.6f * calm),
                    1f);
            }
            case LetterMode.Flap:
            {
                const float c1 = 1.70158f, c3 = c1 + 1f; // a split-flap board: swings open from the middle (the vertical twin of Flip)
                float u = t - 1f;
                float s = t >= 1f ? 1f : 1f + (c3 * u * u * u) + (c1 * u * u);
                return new State(MathF.Min(1f, t * 3f), 0f, 0f, 1f, MathF.Max(0.02f, s));
            }
            default:
                return State.Identity;
        }
    }

    /// <summary>Ease out with bounces: 0 -> 1, never above 1, exactly 1 from t = 1.</summary>
    private static float BounceOut(float x)
    {
        const float n1 = 7.5625f, d1 = 2.75f;
        if (x >= 1f)
            return 1f;
        if (x < 1f / d1)
            return n1 * x * x;
        if (x < 2f / d1)
        {
            x -= 1.5f / d1;
            return (n1 * x * x) + 0.75f;
        }
        if (x < 2.5f / d1)
        {
            x -= 2.25f / d1;
            return (n1 * x * x) + 0.9375f;
        }
        x -= 2.625f / d1;
        return (n1 * x * x) + 0.984375f;
    }

    /// <summary>Ease out like a spring: 0 -> 1 with an overshoot (up to about 1.37) that rings down; exactly 0 at t = 0 and exactly 1 from t = 1.</summary>
    private static float ElasticOut(float x)
    {
        if (x <= 0f)
            return 0f;
        if (x >= 1f)
            return 1f;
        const float c4 = (2f * MathF.PI) / 3f;
        return (MathF.Pow(2f, -10f * x) * MathF.Sin(((x * 10f) - 0.75f) * c4)) + 1f;
    }

    /// <summary>A fixed pseudo random number in [0, 1) for a letter and a salt: the same on every run and frame (see <see cref="Mix"/>).</summary>
    private static float Hash01(int letter, int salt) => (Mix(unchecked((uint)((letter * 7919) + (salt * 104729) + 1))) >> 8) / 16777216f;

    /// <summary>The place of each letter in the order (0 = takes its turn first).</summary>
    private static int[] Places(LetterOrder order, int count)
    {
        var place = new int[count];
        if (order == LetterOrder.Forward || order == LetterOrder.Backward)
        {
            for (int i = 0; i < count; i++)
                place[i] = order == LetterOrder.Forward ? i : count - 1 - i;
            return place;
        }

        var keys = new double[count];
        var index = new int[count];
        double middle = (count - 1) / 2.0;
        for (int i = 0; i < count; i++)
        {
            index[i] = i;
            double tie = i * 1e-6; // equal keys keep the left letter first
            keys[i] = order switch
            {
                LetterOrder.CenterOut => Math.Abs(i - middle) + tie,
                LetterOrder.EdgesIn => -Math.Abs(i - middle) + tie,
                _ => (Mix((uint)i) / (double)uint.MaxValue) + tie,
            };
        }
        Array.Sort(keys, index);
        for (int rank = 0; rank < count; rank++)
            place[index[rank]] = rank;
        return place;
    }

    // A fixed scramble, so "Random" is the same on every run and every frame
    private static uint Mix(uint x)
    {
        unchecked
        {
            x = (x + 0x9E3779B9u) * 0x85EBCA6Bu;
            x ^= x >> 13;
            x *= 0xC2B2AE35u;
            x ^= x >> 16;
            return x;
        }
    }
}
