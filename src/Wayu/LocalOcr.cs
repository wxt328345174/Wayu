using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using RapidOcrNet;
using SkiaSharp;

namespace Wayu;

internal enum ChatHeader { Unknown, Broadcast, System, Party, Team, All }
internal readonly record struct ChatInk(ChatHeader Header, bool Self = false, bool BodyOnly = false);
internal readonly record struct OcrRow(string Text, SKRectI? Bounds = null, ChatInk Ink = default);
internal readonly record struct OcrScan(OcrRow[] Rows, int Candidates, int Reused, int Inferred, int Filtered, int Rejected);

public sealed class LocalOcr : IDisposable
{
    internal const int MaxLines = 16;
    const int MaxLineHeight = 60;
    readonly TextRecognizer ocr = new();
    List<CachedLine> previous = [];

    public LocalOcr()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "models");
        ocr.InitModel(Path.Combine(path, "zh.onnx"), Path.Combine(path, "zh.txt"), 2);
    }

    static bool Bright(SKColor c) =>
        Math.Max(c.Red, Math.Max(c.Green, c.Blue)) >= 166 && c.Green + c.Blue + c.Red >= 350;

    // A short scrollbar can fit inside one text line. Unlike a glyph it has a solid,
    // several-pixel-wide shaft. Measure across the run away from its rounded ends.
    static bool IsBar(ReadOnlySpan<SKColor> pixels, int w, int x, int top, int end)
    {
        int height = end - top;
        if (height > MaxLineHeight) return true;
        if (height < 20 || x < w / 2) return false;
        bool Filled(ReadOnlySpan<SKColor> data, int col) => Bright(data[(top + 2) * w + col]) &&
            Bright(data[((top + end) / 2) * w + col]) && Bright(data[(end - 3) * w + col]);
        int left = x, right = x + 1;
        while (left > 0 && right - left <= height / 2 && Filled(pixels, left - 1)) left--;
        while (right < w && right - left <= height / 2 && Filled(pixels, right)) right++;
        return right - left >= 4 && right - left <= height / 2;
    }

    // Chat is horizontally aligned. Find bright strokes and crop each baseline with a small margin.
    internal static List<SKRectI> Rows(SKBitmap image)
    {
        int w = image.Width, h = image.Height;
        // WGC readback creates tightly packed BGRA. Subsets and imports may need conversion.
        ReadOnlySpan<SKColor> pixels = image.ColorType == SKColorType.Bgra8888 &&
            image.AlphaType == SKAlphaType.Opaque && image.RowBytes == w * 4
            ? MemoryMarshal.Cast<byte, SKColor>(image.GetPixelSpan()) : image.Pixels;
        var left = new int[h]; var right = new int[h];
        var runs = new (int End, bool IsBar)[w];
        var columns = new ulong[w];
        var rowHits = new int[w];
        Array.Fill(left, w);
        var boxes = new List<SKRectI>();
        int first = -1, last = -1;
        for (int y = 0; y <= h; y++)
        {
            int hits = 0;
            for (int x = 0; y < h && x < w; x++)
            {
                var c = pixels[y * w + x];
                if (!Bright(c)) continue;
                // Ignore scrollbars for line detection without narrowing the OCR crop.
                ref var run = ref runs[x];
                if (y >= run.End)
                {
                    int end = y + 1;
                    while (end < h && Bright(pixels[end * w + x])) end++;
                    run = (end, IsBar(pixels, w, x, y, end));
                }
                if (run.IsBar) continue;
                // A bright wall has no adjacent shadow. A glyph generally does, even over pale scenery.
                int near = Math.Min(3, h - 1 - y);
                var below = pixels[(y + near) * w + x];
                var beside = pixels[y * w + Math.Max(0, x - 3)];
                if (c.Green + c.Blue + c.Red - Math.Min(below.Red + below.Green + below.Blue, beside.Red + beside.Green + beside.Blue) < 96) continue;
                left[y] = Math.Min(left[y], x); right[y] = x; rowHits[hits++] = x;
            }
            if (hits >= 3 && hits < w * .86)
            {
                if (first < 0) first = y;
                last = y;
                if (y - first < MaxLineHeight)
                    for (int i = 0; i < hits; i++) columns[rowHits[i]] |= 1UL << (y - first);
            }
            else if (first >= 0 && (y == h || y - last > 1))
            {
                int ht = last - first + 1;
                if (ht >= 7 && ht <= MaxLineHeight)
                {
                    int pad = Math.Clamp(ht / 4, 2, 9);
                    int leftEdge = w, rightEdge = -1;
                    for (int yy = first; yy <= last; yy++)
                    {
                        leftEdge = Math.Min(leftEdge, left[yy]);
                        rightEdge = Math.Max(rightEdge, right[yy]);
                    }
                    int top = first, bottom = last;
                    if (TrimScenery(pixels, w, columns, first, ht, leftEdge, ref rightEdge, out top, out bottom))
                        pad = Math.Clamp((bottom - top + 1) / 4, 2, 9);
                    int x0 = Math.Max(0, leftEdge - pad);
                    int x1 = Math.Min(w, rightEdge + pad + 1);
                    if (x1 - x0 >= (bottom - top + 1) * .65)
                        boxes.Add(new(x0, Math.Max(0, top - pad), x1, Math.Min(h, bottom + 1 + pad)));
                }
                first = -1;
                Array.Clear(columns);
            }
        }
        GC.KeepAlive(image);
        return boxes;
    }

    // Columns of already-qualified foreground are stored as row bits; only inspect raw
    // pixels inside a well separated right island, never rescan the entire capture.
    static bool TrimScenery(ReadOnlySpan<SKColor> pixels, int width, ReadOnlySpan<ulong> columns,
        int first, int height, int left, ref int right, out int top, out int bottom)
    {
        top = first;
        bottom = first + height - 1;
        int cut = right;
        for (int end = right; end > left;)
        {
            int start = end;
            while (start > left && columns[start - 1] != 0) start--;
            int preceding = start - 1;
            while (preceding >= left && columns[preceding] == 0) preceding--;

            ulong body = 0, island = 0;
            int bodyColumns = 0, strokes = 0;
            for (int x = left; x <= preceding; x++)
            {
                if (columns[x] == 0) continue;
                bodyColumns++;
                if (x == left || columns[x - 1] == 0) strokes++;
                body |= columns[x];
            }
            if (body == 0 || strokes < 3) break;
            int bodyTop = BitOperations.TrailingZeroCount(body);
            int bodyBottom = 63 - BitOperations.LeadingZeroCount(body);
            int bodyHeight = bodyBottom - bodyTop + 1;
            int bodyGap = Math.Max(8, bodyHeight * 2 / 3);
            if (bodyColumns < bodyHeight || start - preceding - 1 < bodyGap ||
                preceding - left + 1 < bodyHeight * 2) break;

            for (int x = start; x <= end; x++) island |= columns[x];
            int y0 = BitOperations.TrailingZeroCount(island), y1 = 63 - BitOperations.LeadingZeroCount(island);
            int islandHeight = y1 - y0 + 1;
            int islandWidth = end - start + 1;
            // A fading I or l can be as solid and dim as scenery. Keep a full-height
            // upright stroke ending near the baseline, even after a large word gap.
            if (islandHeight >= 5 * islandWidth && 3 * islandHeight >= 2 * bodyHeight &&
                y0 >= bodyTop - Math.Max(2, bodyHeight / 5) &&
                Math.Abs(y1 - bodyBottom) <= Math.Max(2, bodyHeight / 5)) break;

            bool tinySpeck = islandHeight <= 3 && islandWidth <= 3;
            int overlap = Math.Max(0, Math.Min(y1, bodyBottom) - Math.Max(y0, bodyTop) + 1);
            bool severelyOffBaseline = overlap * 3 < Math.Min(islandHeight, bodyHeight) ||
                bodyTop - y0 >= Math.Max(5, bodyHeight / 2) ||
                y1 - bodyBottom >= Math.Max(5, bodyHeight / 2);

            if (!tinySpeck && !severelyOffBaseline)
            {
                if (islandHeight < Math.Max(5, bodyHeight / 4) || islandWidth < 3) break;
                // Dense, nearly uniform blocks are unlike separated glyph strokes.
                var reference = pixels[(first + (y0 + y1) / 2) * width + (start + end) / 2];
                int solid = 0;
                for (int y = y0; y <= y1; y++)
                for (int x = start; x <= end; x++)
                {
                    var color = pixels[(first + y) * width + x];
                    if (Bright(color) && Math.Abs(color.Red - reference.Red) <= 5 &&
                        Math.Abs(color.Green - reference.Green) <= 5 && Math.Abs(color.Blue - reference.Blue) <= 5)
                        solid++;
                }
                int area = islandWidth * islandHeight;
                bool offBaseline = y0 < bodyTop - Math.Max(2, bodyHeight / 5) ||
                    y1 > bodyBottom + Math.Max(2, bodyHeight / 5);
                int brightness = Math.Max(reference.Red, Math.Max(reference.Green, reference.Blue));
                if (solid * 100 < area * 95 || (!offBaseline && brightness >= 215)) break;
            }

            top = first + bodyTop;
            bottom = first + bodyBottom;
            cut = preceding;
            end = preceding;
        }
        if (cut == right) return false;
        right = cut;
        return true;
    }


    enum Ink { Unknown, Gold, Violet, Purple, Blue, Yellow, Red, White }

    static readonly (int R, int G, int B)[] InkPalette =
        [(255,225,133), (255,158,247), (186,175,255), (154,198,218), (234,238,178), (240,92,87), (255,255,255)];

    static readonly (int R, int G, int B)[] NormalizedInkPalette = InkPalette.Select(c =>
    {
        int scale = Math.Max(c.R, Math.Max(c.G, c.B));
        return (c.R * 255 / scale, c.G * 255 / scale, c.B * 255 / scale);
    }).ToArray();

    static Ink ColorOf(SKColor pixel)
    {
        int high = Math.Max(pixel.Red, Math.Max(pixel.Green, pixel.Blue));
        if (high < 145 || pixel.Red + pixel.Green + pixel.Blue < 290) return Ink.Unknown;
        int r = (pixel.Red * 255 + high / 2) / high, g = (pixel.Green * 255 + high / 2) / high,
            b = (pixel.Blue * 255 + high / 2) / high;
        int best = int.MaxValue;
        Ink ink = Ink.Unknown;
        for (int i = 0; i < NormalizedInkPalette.Length; i++)
        {
            var (nr, ng, nb) = NormalizedInkPalette[i];
            int dr = r - nr, dg = g - ng, db = b - nb;
            int distance = dr * dr + dg * dg + db * db;
            if (distance < best) { best = distance; ink = (Ink)(i + 1); }
        }
        return best <= 31 * 31 ? ink : Ink.Unknown;
    }

    readonly record struct InkRun(Ink Color, int Start, int End, int Columns, int Hits, int Raw, int Top, int Bottom)
    {
        public bool Strokes(int height) => Columns >= Math.Max(3, height / 7) &&
            Hits >= Math.Max(8,height / 2) && Bottom - Top >= Math.Max(4,height / 4) &&
            Raw < .78 * (End - Start) * Math.Max(1,Bottom - Top + 1);
    }

    // One color analysis for this row frame. Confidence comes from several columns
    // of contrasting strokes and their order, never from a free-floating pixel.
    internal static ChatInk AnalyzeInk(SKBitmap image, SKRectI box)
    {
        if (box.Width < 3 || box.Height < 5) return default;
        int width = image.Width, height = image.Height, stride = image.RowBytes / 4;
        bool packed = image.ColorType == SKColorType.Bgra8888 && image.AlphaType == SKAlphaType.Opaque;
        ReadOnlySpan<SKColor> pixels = packed ? MemoryMarshal.Cast<byte, SKColor>(image.GetPixelSpan()) : image.Pixels;
        if (!packed) stride = width;
        const int colors = 8;
        Span<int> support = stackalloc int[colors], raw = stackalloc int[colors],
            top = stackalloc int[colors], bottom = stackalloc int[colors];
        var runs = new List<InkRun>(6);
        int gap = Math.Max(2,box.Height / 3);
        int foregroundStart = -1;
        for (int x = box.Left; x < box.Right; x++)
        {
            support.Clear(); raw.Clear(); top.Fill(box.Bottom); bottom.Clear();
            for (int y = box.Top; y < box.Bottom; y++)
            {
                var pixel = pixels[y * stride + x];
                Ink color = ColorOf(pixel);
                if (color == Ink.Unknown && !Bright(pixel)) continue;
                int ci = (int)color; raw[ci]++;
                var side = pixels[y * stride + Math.Max(0, x - 3)];
                var below = pixels[Math.Min(height - 1,y + 3) * stride + x];
                int light = pixel.Red + pixel.Green + pixel.Blue;
                if (light - Math.Min(side.Red + side.Green + side.Blue, below.Red + below.Green + below.Blue) < 75) continue;
                support[ci]++; top[ci] = Math.Min(top[ci],y); bottom[ci] = Math.Max(bottom[ci],y);
            }
            int winner = 0, total = support[0];
            for (int i = 1; i < colors; i++)
            {
                total += support[i];
                if (support[i] > support[winner]) winner = i;
            }
            if (total < 2) continue;
            if (foregroundStart < 0) foregroundStart = x;
            if (support[winner] * 3 < total * 2) winner = 0;
            var colorWinner = (Ink)winner;
            if (runs.Count != 0 && runs[^1] is var previous && previous.Color == colorWinner && x - previous.End <= gap)
                runs[^1] = new(colorWinner, previous.Start, x + 1, previous.Columns + 1, previous.Hits + support[winner],
                    previous.Raw + raw[winner], Math.Min(previous.Top,top[winner]), Math.Max(previous.Bottom,bottom[winner]));
            else runs.Add(new(colorWinner,x,x + 1,1,support[winner],raw[winner],top[winner],bottom[winner]));
        }
        GC.KeepAlive(image);
        var strong = runs.Where(run => run.Strokes(box.Height)).ToArray();
        if (strong.Length == 0) return default;
        if (strong[0].Color == Ink.White && strong.All(run => run.Color == Ink.White))
            return new(ChatHeader.Unknown, BodyOnly: true);
        var first = strong[0];
        if (foregroundStart <= 0 || first.Start - foregroundStart > Math.Max(2,box.Height / 4))
            return default; // Missing or ambiguous beginning.
        if (first.Color is Ink.Gold or Ink.Violet or Ink.Purple)
        {
            // A second, conflicting notice color before the body is ambiguous.
            if (strong.Skip(1).TakeWhile(run => run.Color != Ink.White)
                .Any(run => run.Color is Ink.Gold or Ink.Violet or Ink.Purple && run.Color != first.Color))
                return default;
            return new(first.Color switch
            {
                Ink.Gold => ChatHeader.Broadcast,
                Ink.Violet => ChatHeader.System,
                _ => ChatHeader.Party
            });
        }
        // Color only describes the header if it begins at the first glyph. The next
        // reliable run must be a nearby speaker before any reliable white body.
        if (strong.Length > 1 && first.Color == Ink.Blue && strong[1].Color == Ink.Yellow &&
            strong[1].Start - first.End <= box.Height &&
            first.End - first.Start <= 5 * (first.Bottom - first.Top + 1) &&
            strong.Skip(2).TakeWhile(run => run.Color != Ink.White).All(run => run.Color == Ink.Yellow))
            return new(ChatHeader.Unknown, Self: true);
        // For matching speaker/header strokes, the same palette can form one run.
        if (strong.Length > 1 && strong.Skip(1).Any(run => run.Color == Ink.White) &&
            first.End - first.Start >= box.Height)
            return first.Color switch
            {
                Ink.Red => new(ChatHeader.All),
                Ink.Blue => new(ChatHeader.Team),
                _ => default
            };
        return default;
    }

    // Keep only the packed model inputs from the last scan. A row can scroll to
    // another position, and even a rejected row has a result worth reusing.
    sealed class CachedLine(SKBitmap crop)
    {
        public SKBitmap Crop { get; } = crop;
        public string Text = "";
        readonly SKImageInfo info = crop.Info;
        readonly int stride = crop.RowBytes;

        public string? FindText(List<CachedLine> rows)
        {
            foreach (var old in rows)
                if (old.info == info && old.stride == stride && old.Crop.GetPixelSpan().SequenceEqual(Crop.GetPixelSpan()))
                    return old.Text;
            return null;
        }
    }

    string Recognize(SKBitmap crop, CancellationToken token)
    {
        var result = ocr.GetTextLine(crop, token);
        return result.Chars?.Length > 0 && result.CharScores?.Average() >= .68f
            ? string.Concat(result.Chars).Trim() : "";
    }

    public string[] Read(SKBitmap image, CancellationToken token) => Read(image, token, out _, out _);

    internal string[] Read(SKBitmap image, CancellationToken token, out int candidates, out int reused)
    {
        var scan = ReadDetailed(image, token, useColor: false);
        candidates = scan.Candidates;
        reused = scan.Reused;
        return scan.Rows.Where(row => row.Text.Length > 0).Select(row => row.Text).ToArray();
    }

    internal OcrScan ReadDetailed(SKBitmap image, CancellationToken token, bool useColor = true)
    {
        token.ThrowIfCancellationRequested();
        var boxes = Rows(image);
        int candidates = boxes.Count, reused = 0, inferred = 0, filtered = 0, rejected = 0;
        lock (ocr)
        {
            var next = new List<CachedLine>(Math.Min(MaxLines, candidates));
            try
            {
                var lines = new List<OcrRow>();
                foreach (var box in boxes.TakeLast(MaxLines))
                {
                    token.ThrowIfCancellationRequested();
                    var ink = useColor ? AnalyzeInk(image, box) : default;
                    if (ink.Header is ChatHeader.Broadcast or ChatHeader.System or ChatHeader.Party)
                    {
                        filtered++;
                        lines.Add(new("", box, ink));
                        continue;
                    }
                    using var row = new SKBitmap();
                    if (!image.ExtractSubset(row, box)) { rejected++; lines.Add(new("", box)); continue; }
                    var line = new CachedLine(row.Copy() ?? throw new InvalidOperationException());
                    next.Add(line);
                    string? match = line.FindText(previous);
                    if (match != null) reused++;
                    else inferred++;
                    line.Text = match ?? Recognize(line.Crop, token);
                    if (line.Text.Length == 0) rejected++;
                    lines.Add(new(line.Text,box,ink));
                }
                token.ThrowIfCancellationRequested();
                (previous, next) = (next, previous);
                return new(lines.ToArray(),candidates,reused,inferred,filtered,rejected);
            }
            finally
            {
                // On failure discard the partial scan instead of replacing the last complete one.
                Release(next);
            }
        }
    }

    static void Release(List<CachedLine> rows)
    {
        foreach (var line in rows) line.Crop.Dispose();
        rows.Clear();
    }

    internal void ClearCache()
    {
        lock (ocr) Release(previous);
    }

    public void Dispose()
    {
        lock (ocr)
        {
            Release(previous);
            ocr.Dispose();
        }
    }
}

public sealed class FrameChanges
{
    byte[] outline = [];
    int width, height;

    void Flip(int sample) => outline[sample >> 3] ^= (byte)(1 << (sample & 7));

    // Compare the shapes of bright glyphs instead of hashing the animated background.
    public bool Changed(SKBitmap frame)
    {
        bool resized = width != frame.Width || height != frame.Height;
        if (resized)
        {
            width = frame.Width;
            height = frame.Height;
            outline = new byte[(width * height + 31) / 32]; // One bit per four pixels.
        }
        var pixels = frame.GetPixelSpan();
        // Defer the first five edits so a minor change doesn't replace the reference frame.
        Span<int> pending = stackalloc int[5];
        int count = 0;
        int stride = frame.RowBytes;
        for (int i = 0; i < width * height; i += 4)
        {
            int index = stride == width * 4 ? i * 4 : i / width * stride + i % width * 4;
            int bright = Math.Max(pixels[index], Math.Max(pixels[index + 1], pixels[index + 2]));
            int sample = i / 4;
            bool wasBright = (outline[sample >> 3] & (1 << (sample & 7))) != 0;
            if ((bright >= 172) == wasBright) continue;
            if (count < pending.Length) pending[count++] = sample;
            else Flip(sample);
        }
        GC.KeepAlive(frame);
        if (!resized && count < pending.Length) return false;
        for (int i = 0; i < count; i++) Flip(pending[i]);
        return true;
    }
}
