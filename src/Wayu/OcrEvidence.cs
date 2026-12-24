using System.Globalization;
using System.Numerics;
using System.Text;
using SkiaSharp;

namespace Wayu;

// Only the cached crop and recent readings retain these monochrome columns.
internal sealed class SpeakerOutline(bool red, ulong[] columns)
{
    readonly bool redInk = red;
    readonly ulong[] strokes = columns;

    internal int Fingerprint()
    {
        var hash = new HashCode();
        hash.Add(redInk);
        foreach (var column in strokes) hash.Add(column);
        return hash.ToHashCode();
    }

    internal bool Matches(SpeakerOutline other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (redInk != other.redInk || Math.Abs(strokes.Length - other.strokes.Length) > 4) return false;
        // Allow a few columns of crop padding. Check the name end separately
        // so a shared channel prefix cannot dominate a short nickname.
        int n = Math.Min(strokes.Length, other.strokes.Length);
        for (int dx = -2; dx <= 2; dx++)
        {
            int length = n - Math.Abs(dx);
            if (length < 6) continue;
            var a = strokes.AsSpan(Math.Max(0, dx), length);
            var b = other.strokes.AsSpan(Math.Max(0, -dx), length);
            if (Close(a, b) && Close(a[(length / 2)..], b[(length / 2)..])) return true;
        }
        return false;
    }

    internal static bool Close(ReadOnlySpan<ulong> a, ReadOnlySpan<ulong> b)
    {
        int union = 0, difference = 0;
        for (int x = 0; x < a.Length; x++)
        {
            union += BitOperations.PopCount(a[x] | b[x]);
            difference += BitOperations.PopCount(a[x] ^ b[x]);
        }
        return union >= 12 && difference * 5 <= union;
    }
}

internal readonly record struct OcrRow(string Text, SKRectI? Bounds = null, ChatInk Ink = default,
    float[]? Scores = null, long Sample = 0)
{
    internal HeaderInk HeaderInk { get; init; }
    internal SpeakerOutline? Outline { get; init; }
    internal bool Segmented { get; init; }

    // RapidOcrNet scores dictionary entries. The parser indexes UTF-16 in trimmed text.
    internal static OcrRow Decode(string[]? chars, float[]? scores)
    {
        if (chars is not { Length: > 0 } || scores is not { Length: > 0 } || !(scores.Average() >= .68f))
            return new("");
        string raw = string.Concat(chars);
        string text = raw.Trim();
        if (text.Length == 0 || chars.Length != scores.Length || scores.Any(s => !(s is >= 0 and <= 1)))
            return new(text);
        if (raw.Length == chars.Length && text.Length == raw.Length && chars.All(c => c is { Length: 1 }))
            return new(text, Scores: scores);

        var units = new float[raw.Length];
        int offset = 0;
        for (int i = 0; i < chars.Length; i++)
        {
            var glyph = chars[i];
            if (string.IsNullOrEmpty(glyph)) return new(text);
            units.AsSpan(offset, glyph.Length).Fill(glyph.Length == 1 || glyph.Length == 2 && char.IsSurrogatePair(glyph, 0)
                ? scores[i] : float.NaN);
            offset += glyph.Length;
        }
        int start = raw.Length - raw.AsSpan().TrimStart().Length;
        return new(text, Scores: units.AsSpan(start, text.Length).ToArray());
    }

    // A compatibility expansion or a composed grapheme must not lend its score
    // to one of its parts. Preserve the mapping of the unambiguous text around it.
    internal ReadOnlySpan<float> NormalizedScores(string text)
    {
        if (Scores == null || Scores.Length != Text.Length) return [];
        string raw = Text.Trim();
        int start = Text.Length - Text.AsSpan().TrimStart().Length;
        var original = Scores.AsSpan(start, raw.Length);
        if (OnlyWidthChanges(raw, text)) return original;
        var mapped = new float[text.Length];
        int offset = 0;
        var elements = StringInfo.GetTextElementEnumerator(raw);
        while (elements.MoveNext())
        {
            string source = elements.GetTextElement();
            string target = source.Normalize(NormalizationForm.FormKC);
            if (!text.AsSpan(offset).StartsWith(target, StringComparison.Ordinal)) return [];
            bool single = Rune.TryGetRuneAt(source, 0, out var a) && a.Utf16SequenceLength == source.Length &&
                          Rune.TryGetRuneAt(target, 0, out var b) && b.Utf16SequenceLength == target.Length;
            mapped.AsSpan(offset, target.Length).Fill(single ? original[elements.ElementIndex] : float.NaN);
            offset += target.Length;
        }
        return offset == text.Length ? mapped : [];
    }

    // Full-width punctuation in the prefix is common. It does not require
    // allocating or normalizing each text element again on every cached row.
    static bool OnlyWidthChanges(string raw, string text)
    {
        if (raw.Length != text.Length) return false;
        for (int i = 0; i < raw.Length; i++)
            if (raw[i] != text[i] && raw[i] is not ('\u3000' or >= '\uFF01' and <= '\uFF5E')) return false;
        return true;
    }
}

internal sealed record ChatEvidence(float[] Body, float[] Speaker, bool ExplicitChannel = true)
{
    // The same raster reused after scrolling is still one observation. A wrapped
    // line can change while the other part of the message remains pixel-identical.
    internal long SpeakerSample { get; init; }
    internal HeaderInk HeaderInk { get; init; }
    long[]? BodySamples { get; init; }
    internal long BodySample(int offset) => (uint)offset < (uint)Body.Length
        ? BodySamples?[offset] ?? SpeakerSample : 0;

    internal static ChatEvidence? Parse(OcrRow row, string text, int start, int colon, int end, bool hasChannel)
    {
        var scores = row.NormalizedScores(text);
        if (scores.IsEmpty) return hasChannel ? null : new([], [], false);
        float[] speaker = Trimmed(text, scores, start, colon);
        float[] body = Trimmed(text, scores, colon + 1, end);
        return new(body, speaker, hasChannel) { SpeakerSample = row.Sample, HeaderInk = row.HeaderInk };
    }

    static float[] Trimmed(string text, ReadOnlySpan<float> scores, int start, int end)
    {
        while (start < end && char.IsWhiteSpace(text[start])) start++;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
        return scores[start..end].ToArray();
    }

    internal ChatEvidence Append(OcrRow line, string text)
    {
        int length = text.AsSpan().TrimEnd().Length;
        if (length == 0) return this;
        var scores = line.NormalizedScores(text);
        if (scores.IsEmpty || Body.Length == 0) return this with { Body = [], BodySamples = null };
        float[] combined = [.. Body, float.NaN, .. scores[..length]];
        var sources = new long[combined.Length];
        if (BodySamples == null) sources.AsSpan(0, Body.Length).Fill(SpeakerSample);
        else BodySamples.CopyTo(sources, 0);
        sources.AsSpan(Body.Length + 1).Fill(line.Sample);
        return this with { Body = combined, BodySamples = sources };
    }

    public bool Equals(ChatEvidence? other) => other is not null && ExplicitChannel == other.ExplicitChannel &&
        SpeakerSample == other.SpeakerSample && HeaderInk == other.HeaderInk && Body.AsSpan().SequenceEqual(other.Body) &&
        Speaker.AsSpan().SequenceEqual(other.Speaker) && BodySamples.AsSpan().SequenceEqual(other.BodySamples);
    public override int GetHashCode() => HashCode.Combine(Body.Length, Speaker.Length, ExplicitChannel, SpeakerSample, HeaderInk);
}
