using System.Text;

namespace ScreenRecorder.Core.Transcription;

/// <summary>A piece of recognised text, usually a word, with times in seconds. Text that starts a word begins with a space.</summary>
public sealed record SpokenText(string Text, double Start, double End);

/// <summary>One subtitle. Times are seconds since the session origin.</summary>
public sealed record Caption(double Start, double End, string Text);

/// <summary>Turns recognised words into subtitles that can be read: one or two lines, broken at sentences and pauses.</summary>
public static class Captions
{
    private const int LineLength = 42, MaxLength = LineLength * 2 - 4;
    private const double MaxSeconds = 6, PauseSeconds = 0.8, MinSeconds = 0.5;

    /// <param name="from">No caption starts before this (normally the end of the previous one).</param>
    /// <param name="until">No caption ends after this.</param>
    public static List<Caption> Build(IEnumerable<SpokenText> texts, double from, double until)
    {
        var result = new List<Caption>();
        var line = new StringBuilder();
        double start = 0, end = 0;
        void Flush()
        {
            var text = line.ToString().Trim();
            line.Clear();
            if (text.Length == 0) return;
            double s = Math.Clamp(start, from, until), e = Math.Clamp(end, s, until);
            result.Add(new Caption(s, e, Wrap(text)));
            from = e;
        }

        foreach (var w in Words(texts))
        {
            if (line.Length > 0)
            {
                bool sentence = line[^1] is '.' or '?' or '!' or '…' or '。' or '？' or '！';
                if (line.Length + w.Text.Length > MaxLength || w.End - start > MaxSeconds || w.Start - end > PauseSeconds
                    || (sentence && line.Length > LineLength / 2)) Flush();
            }
            if (line.Length == 0) start = w.Start;
            line.Append(w.Text);
            end = Math.Max(w.End, w.Start);
        }
        Flush();

        // Very short ones stay up a little longer where there's room.
        for (int i = 0; i < result.Count; i++)
        {
            double limit = i + 1 < result.Count ? result[i + 1].Start : until;
            var c = result[i];
            if (c.End - c.Start < MinSeconds) result[i] = c with { End = Math.Max(c.End, Math.Min(limit, c.Start + MinSeconds)) };
        }
        result.RemoveAll(c => c.End - c.Start < 0.001);
        return result;
    }

    /// <summary>Joins word pieces: a new word starts with a space, or anywhere in scripts written without spaces.</summary>
    private static IEnumerable<SpokenText> Words(IEnumerable<SpokenText> texts)
    {
        SpokenText? word = null;
        foreach (var t in texts)
        {
            if (t.Text.Length == 0) continue;
            if (word is not null && !char.IsWhiteSpace(t.Text[0]) && !IsUnspaced(t.Text[0]))
            {
                word = word with { Text = word.Text + t.Text, End = Math.Max(word.End, t.End) };
                continue;
            }
            if (word is not null) yield return word;
            word = t;
        }
        if (word is not null) yield return word;
    }

    // Kana, CJK ideographs, Thai, Lao, Khmer, Burmese
    private static bool IsUnspaced(char c) => c is >= '\u3040' and <= '\u9fff' or >= '\u0e00' and <= '\u0eff' or >= '\u1000' and <= '\u109f' or >= '\u1780' and <= '\u17ff';

    private static string Wrap(string text)
    {
        if (text.Length <= LineLength) return text;
        int best = -1;
        for (int i = 1; i < text.Length; i++)
            if (text[i] == ' ' && (best < 0 || Math.Abs(i - text.Length / 2) < Math.Abs(best - text.Length / 2))) best = i;
        return best < 0 ? text : $"{text[..best]}\n{text[(best + 1)..]}";
    }
}
