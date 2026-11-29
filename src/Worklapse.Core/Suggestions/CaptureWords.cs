using Worklapse.Core.History;

namespace Worklapse.Core.Suggestions;

/// <summary>What a capture's words (<see cref="CaptureWords"/>) come from: its app, site and window title, and the words read off its screen.</summary>
public readonly record struct CaptureText(string? App, string? Site, string? Title, IReadOnlyCollection<string>? Screen = null);

/// <summary>Does something with one word, prefixed (<see cref="CaptureWords"/>); the span is reused for the next one.</summary>
internal delegate void WordAction<in TState>(TState state, ReadOnlySpan<char> word);

/// <summary>
/// The words a capture is classified by: its app, its site, the words of its window title, and the words read off its
/// screen. Each kind is kept apart by a prefix, so "presayo" in a title and "presayo" on the screen weigh differently.
/// </summary>
public static class CaptureWords
{
    public const string AppPrefix = "app:";
    public const string SitePrefix = "site:";
    public const string TitlePrefix = "title:";
    public const string ScreenPrefix = "screen:";

    /// <summary>The shortest title word kept; shorter ones are mostly noise ("a", "-").</summary>
    private const int MinTitleWordLength = 2;

    /// <param name="screenWords">Words read off the capture's screen (<see cref="ScreenWords"/>), if any.</param>
    public static List<string> Of(CaptureRecord capture, IReadOnlyCollection<string>? screenWords = null) =>
        Of(new CaptureText(capture.AppName, capture.Site, capture.WindowTitle, screenWords));

    public static List<string> Of(string? app, string? site, string? title, IReadOnlyCollection<string>? screenWords = null) =>
        Of(new CaptureText(app, site, title, screenWords));

    public static List<string> Of(CaptureText text)
    {
        var words = new List<string>();
        var buffer = new char[64];
        ForEach(text, ref buffer, words, static (list, word) => list.Add(new string(word)));
        return words;
    }

    /// <summary>
    /// Each of the words <see cref="Of(CaptureText)"/> gives, in the same order, written into <paramref name="buffer"/>
    /// (grown when a word needs it) instead of a string of its own: training goes over millions of them.
    /// </summary>
    internal static void ForEach<TState>(CaptureText text, ref char[] buffer, TState state, WordAction<TState> action)
    {
        if (!string.IsNullOrEmpty(text.App))
            action(state, Prefixed(ref buffer, AppPrefix, text.App, lower: true));
        if (!string.IsNullOrEmpty(text.Site))
            action(state, Prefixed(ref buffer, SitePrefix, text.Site, lower: true));
        if (text.Title is { } title)
            for (var position = 0; NextWord(title, ref position, MinTitleWordLength, keepUnderscores: false, out var word);)
                action(state, Prefixed(ref buffer, TitlePrefix, title.AsSpan(word), lower: true));
        if (text.Screen is { } screen)
            foreach (var word in screen)
                action(state, Prefixed(ref buffer, ScreenPrefix, word, lower: false)); // lower case already
    }

    /// <summary>
    /// The words of a text, lower case, split at anything that isn't a letter or digit (so "bride-of-frankensystem" gives
    /// "bride", "of", "frankensystem"), at least <paramref name="minLength"/> long and not all digits.
    /// </summary>
    /// <param name="keepUnderscores">Underscores join words instead ("direct_thermal_preset" stays one).</param>
    public static IEnumerable<string> Split(string? text, int minLength, bool keepUnderscores = false)
    {
        if (string.IsNullOrEmpty(text))
            yield break;
        for (var position = 0; NextWord(text, ref position, minLength, keepUnderscores, out var word);)
            yield return text[word].ToLowerInvariant();
    }

    /// <summary>The next word of <paramref name="text"/> from <paramref name="position"/> on, as <see cref="Split"/> keeps them.</summary>
    private static bool NextWord(string text, ref int position, int minLength, bool keepUnderscores, out Range word)
    {
        var start = -1;
        for (var i = position; i <= text.Length; i++)
        {
            var inWord = i < text.Length && (char.IsLetterOrDigit(text[i]) || keepUnderscores && text[i] == '_');
            if (inWord && start < 0)
                start = i;
            else if (!inWord && start >= 0)
            {
                var candidate = text.AsSpan(start, i - start);
                if (candidate.Length >= minLength && !AllDigits(candidate))
                {
                    (position, word) = (i, start..i);
                    return true;
                }
                start = -1;
            }
        }
        (position, word) = (text.Length + 1, default);
        return false;
    }

    private static bool AllDigits(ReadOnlySpan<char> word)
    {
        foreach (var c in word)
            if (!char.IsDigit(c))
                return false;
        return true;
    }

    private static ReadOnlySpan<char> Prefixed(ref char[] buffer, string prefix, ReadOnlySpan<char> word, bool lower)
    {
        var length = prefix.Length + word.Length;
        if (buffer.Length < length)
            buffer = new char[Math.Max(length, buffer.Length * 2)];
        prefix.CopyTo(buffer);
        var rest = buffer.AsSpan(prefix.Length, word.Length);
        if (lower)
            word.ToLowerInvariant(rest);
        else
            word.CopyTo(rest);
        return buffer.AsSpan(0, length);
    }
}

/// <summary>What is kept of the text read off a screen: its distinct words, for suggestions only.</summary>
public static class ScreenWords
{
    /// <summary>Shorter words read off a screen are mostly OCR noise.</summary>
    public const int MinLength = 3;

    /// <summary>
    /// The distinct words of some text read off a screen, as <see cref="CaptureWords.Split"/> gives them, identifiers with
    /// underscores kept whole: on screen they name things (tables, files) that tell projects apart.
    /// </summary>
    public static string[] Of(string text) => CaptureWords.Split(text, MinLength, keepUnderscores: true).Distinct().ToArray();
}
