using System.Numerics;
using SkiaSharp;

namespace Wayu;

// Only a previously visible, unreadable bottom line can become a pending message.
// Never infer one from the number of new messages on the next scan.
internal sealed class ChatTailRecovery
{
    const int Lifetime = 10_000;
    sealed record Anchor(ChatMatchKey Key, Shape Image);
    sealed record Gap(Shape Image, long At, int Scan, int Pitch);
    Anchor? anchor;
    Gap? gap;

    internal void Reset() => (anchor, gap) = (null, null);
    internal void Expire(long now)
    {
        if (gap != null && now - gap.At > Lifetime) Reset();
    }

    internal LiveSession.PendingChat? Observe(ChatTracker tracker, in ChatTracker.ScanPlan plan, bool pending,
        OcrScan scan, IReadOnlyList<ChatLine> rows, SKBitmap image, string? nickname, long now, int number)
    {
        Expire(now);
        var raw = scan.Rows;
        if (raw.Length == 0) { Reset(); return null; }
        var last = raw[^1];
        if (last.Text.Length == 0)
        {
            // Require an unbroken pair: the last confirmed occurrence and exactly
            // one failed player crop below it. Notices, wrap lines and drafts cannot qualify.
            if (pending || plan.EmitTail || raw.Length < 2 || anchor == null || !tracker.EndsWith(anchor.Key) ||
                last.Ink.Header is not (ChatHeader.All or ChatHeader.Team) || last.Sample == 0 ||
                !anchor.Image.Matches(image, raw[^2]) || !Adjacent(raw[^2], last, out int pitch) ||
                (plan.Keys.Length > 0 && !tracker.EndsWith(plan.Keys[^1])))
            {
                Reset();
                return null;
            }
            if (gap != null)
            {
                if (!gap.Image.Matches(image, last) || Math.Abs(gap.Pitch - pitch) > 2) Reset();
            }
            else if (Shape.Capture(image, last) is { } shape)
                gap = new(shape, now, number, pitch);
            return null;
        }

        var missing = gap;
        gap = null;
        LiveSession.PendingChat? result = null;
        if (!pending && missing != null && anchor != null && tracker.EndsWith(anchor.Key) &&
            plan.EmitTail && plan.Accepted == 2 && plan.Revisions == null &&
            raw.Length >= 3 && rows.Count >= 2 && Player(rows[^1], last) && Player(rows[^2], raw[^2]) &&
            (raw[^3].Text.Length == 0 || plan.Keys.Length >= 3 && tracker.EndsWith(plan.Keys[^3])) &&
            (raw[^2].Ink.Header != ChatHeader.All || plan.Keys[^2].Channel == "全体") &&
            anchor.Image.Matches(image, raw[^3]) && UniqueMatch(missing.Image, image, raw) &&
            Adjacent(raw[^3], raw[^2], out int step) && Math.Abs(step - missing.Pitch) <= 2 &&
            Adjacent(raw[^2], last, out int next) && Math.Abs(next - step) <= 3 &&
            plan.Pending[0].Body != plan.Pending[1].Body &&
            plan.Pending[0].Reading == rows[^2] && plan.Pending[1].Reading == rows[^1])
        {
            var prefix = tracker.Evaluate(rows.Take(rows.Count - 1).ToArray(), nickname);
            if (prefix.EmitTail && prefix.Accepted == 1 && prefix.Revisions == null &&
                prefix.Pending[0].Reading == rows[^2])
                result = new(prefix, prefix.Players.Length, missing.Scan, missing.At);
        }

        // A preview can be confirmed by an idle poll. Check against committed
        // history before using it, even if the immediately preceding frame was idle.
        if (rows.Count == 0 || !Player(rows[^1], last) || plan.Keys.Length == 0 ||
            !(plan.EmitTail || tracker.EndsWith(plan.Keys[^1])))
            anchor = null;
        else if (anchor == null || !anchor.Image.SameSample(last))
            anchor = Shape.Capture(image, last) is { } outline ? new(plan.Keys[^1], outline) : null;
        return result;
    }

    static bool UniqueMatch(Shape missing, SKBitmap image, OcrRow[] raw)
    {
        if (!missing.Matches(image, raw[^2])) return false;
        for (int i = 0; i < raw.Length; i++)
            if (i != raw.Length - 2 && missing.Matches(image, raw[i])) return false;
        return true;
    }

    static bool Player(ChatLine line, OcrRow row) => line.Eligible &&
        ChatLine.NormalizeChannel(line.Channel) is "队伍" or "全体" &&
        line.Evidence is { ExplicitChannel: true, SpeakerSample: > 0 } e &&
        e.SpeakerSample == row.Sample && e.Body.Length == line.Body.Length &&
        e.BodySample(e.Body.Length - 1) == row.Sample;

    static bool Adjacent(OcrRow upper, OcrRow lower, out int step)
    {
        step = 0;
        if (upper.Bounds is not { } a || lower.Bounds is not { } b) return false;
        step = b.MidY - a.MidY;
        int height = Math.Max(a.Height, b.Height);
        return Math.Abs(a.Left - b.Left) <= Math.Max(4, height / 3) &&
            step >= height * 3 / 4 && step <= height * 2;
    }

    // One binary column per glyph column, no color pixels or screenshots retained.
    // Match the end of the text separately so that a long common prefix cannot
    // disguise a changed short message. Ignore vertical scrolling, not horizontal drift.
    sealed class Shape(SKRectI box, ChatInk ink, long sample, ulong[] columns)
    {
        internal bool SameSample(OcrRow row) => sample > 0 && row.Sample == sample && row.Ink == ink;

        internal static Shape? Capture(SKBitmap frame, OcrRow row)
        {
            if (row.Bounds is not { } rect || rect.Height is < 8 or > 64 ||
                rect.Width < rect.Height * 2 || rect.Width > 1024) return null;
            var outline = new ulong[rect.Width];
            return Read(frame, rect, outline) ? new(rect, row.Ink, row.Sample, outline) : null;
        }

        internal bool Matches(SKBitmap frame, OcrRow row)
        {
            if (row.Bounds is not { } rect || row.Ink != ink || rect.Width != box.Width ||
                rect.Height != box.Height || Math.Abs(rect.Left - box.Left) > 2) return false;
            if (SameSample(row)) return true;
            Span<ulong> current = stackalloc ulong[box.Width];
            if (!Read(frame, rect, current)) return false;
            int split = columns.Length - box.Height;
            return Close(columns.AsSpan(0, split), current[..split]) &&
                Close(columns.AsSpan(split), current[split..]);
        }

        static bool Close(ReadOnlySpan<ulong> a, ReadOnlySpan<ulong> b)
        {
            int union = 0, difference = 0;
            for (int x = 0; x < a.Length; x++)
            {
                union += BitOperations.PopCount(a[x] | b[x]);
                difference += BitOperations.PopCount(a[x] ^ b[x]);
            }
            return union >= 12 && difference * 5 <= union;
        }

        static bool Read(SKBitmap frame, SKRectI rect, Span<ulong> result)
        {
            if (frame.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888) ||
                rect.Left < 0 || rect.Top < 0 || rect.Right > frame.Width || rect.Bottom > frame.Height) return false;
            result.Clear();
            var pixels = frame.GetPixelSpan();
            int bright = 0;
            for (int y = 0; y < rect.Height; y++)
            {
                var line = pixels.Slice((rect.Top + y) * frame.RowBytes + rect.Left * 4, rect.Width * 4);
                for (int x = 0; x < result.Length; x++)
                {
                    int i = 4 * x;
                    int a = line[i], b = line[i + 1], c = line[i + 2];
                    if (Math.Max(a, Math.Max(b, c)) < 166 || a + b + c < 350) continue;
                    result[x] |= 1UL << y;
                    if (x >= result.Length - rect.Height && Math.Min(a, Math.Min(b, c)) >= 166) bright++;
                }
            }
            GC.KeepAlive(frame);
            return bright >= 12 && bright < rect.Height * rect.Height / 2;
        }
    }
}
