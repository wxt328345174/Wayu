using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using RapidOcrNet;
using SkiaSharp;

namespace Wayu;

internal enum ChatHeader { Unknown, Broadcast, System, Party, Team, All }
internal readonly record struct ChatInk(ChatHeader Header, bool Self = false, bool BodyOnly = false);
internal readonly record struct HeaderInk(int Width, bool Red);
internal enum OcrReview { None, Kept, Body, Author, Failed }
internal readonly record struct OcrScan(OcrRow[] Rows, int Candidates, int Reused, int Inferred, int Filtered,
    int Rejected, OcrReview Review = OcrReview.None);

public sealed class LocalOcr : IDisposable
{
    internal const int MaxLines = 16;
    const int MaxLineHeight = 60;
    readonly Lock inference = new();
    readonly TextRecognizer? ocr;
    readonly Func<SKBitmap, CancellationToken, OcrRow> recognize;
    long sample;
    List<CachedLine> previous = [];

    internal LocalOcr(Func<SKBitmap, CancellationToken, OcrRow> recognize) => this.recognize = recognize;

    public LocalOcr()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "models");
        ocr = new();
        ocr.InitModel(Path.Combine(path, "zh.onnx"), Path.Combine(path, "zh.txt"), 2);
        recognize = (crop, token) =>
        {
            var result = ocr.GetTextLine(crop, token);
            return OcrRow.Decode(result.Chars, result.CharScores);
        };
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
        // GPU readback creates tightly packed BGRA. Subsets and imports may need conversion.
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
        => AnalyzeInk(image, box, out _, out _);

    static ChatInk AnalyzeInk(SKBitmap image, SKRectI box, out bool playerBody, out HeaderInk headerInk)
    {
        playerBody = false;
        headerInk = default;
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
        if (foregroundStart < 0 || first.Start - foregroundStart > Math.Max(2,box.Height / 4))
            return default; // Missing or ambiguous beginning.
        // Reconstructing a failed line needs more than a colored label. Require
        // room for both label and sender before an adjacent white body.
        if (first.Color is Ink.Blue or Ink.Red)
        {
            int body = 1;
            while (body < strong.Length && (strong[body].Color == first.Color ||
                first.Color == Ink.Blue && strong[body].Color == Ink.Yellow) &&
                strong[body].Start - strong[body - 1].End <= box.Height) body++;
            int span = strong[body - 1].End - first.Start;
            if (body < strong.Length && strong[body].Color == Ink.White &&
                span >= 3 * (first.Bottom - first.Top + 1))
            {
                int space = strong[body].Start - strong[body - 1].End;
                playerBody = space <= box.Height;
                // A tight crop can lose a couple of padding pixels. The colored
                // span is independent of that margin and of the white body.
                if (space <= box.Height + 2 && strong[body - 1].Color == first.Color)
                    headerInk = new(span, first.Color == Ink.Red);
            }
        }
        // At the left edge only corroborate an explicitly parsed label. Never
        // infer a channel or exclude a row from possibly clipped color alone.
        if (foregroundStart == 0) return default;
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
        public OcrRow Reading;
        public bool CanReview, PlayerBody;
        readonly SKImageInfo info = crop.Info;
        readonly int stride = crop.RowBytes;
        // Each list slot owns a reference. Two identical rows can both match
        // the same old input, and the previous list must survive a failed scan.
        int owners = 1;

        public static CachedLine? Reuse(List<CachedLine> rows, ReadOnlySpan<byte> pixels,
            SKImageInfo frame, int pitch, SKRectI box)
        {
            var region = frame.WithSize(box.Width, box.Height);
            int start = box.Top * pitch + box.Left * frame.BytesPerPixel;
            int width = region.RowBytes;
            foreach (var old in rows)
            {
                if (old.info != region) continue;
                // A moved row or a subset can have a different pitch. Compare
                // just the model input, excluding padding and adjacent pixels.
                var packed = old.Crop.GetPixelSpan();
                int y = 0;
                while (y < box.Height && pixels.Slice(start + pitch * y, width)
                    .SequenceEqual(packed.Slice(old.stride * y, width))) y++;
                if (y != box.Height) continue;
                old.owners++;
                return old;
            }
            return null;
        }

        public void Release()
        {
            if (--owners == 0) Crop.Dispose();
        }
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
        lock (inference)
        {
            var next = new List<CachedLine>(Math.Min(MaxLines, candidates));
            try
            {
                var lines = new List<OcrRow>();
                var info = image.Info;
                int pitch = image.RowBytes;
                var pixels = image.GetPixelSpan();
                foreach (var box in boxes.TakeLast(MaxLines))
                {
                    token.ThrowIfCancellationRequested();
                    bool playerBody = false;
                    HeaderInk headerInk = default;
                    var ink = useColor ? AnalyzeInk(image, box, out playerBody, out headerInk) : default;
                    if (ink.Header is ChatHeader.Broadcast or ChatHeader.System or ChatHeader.Party)
                    {
                        filtered++;
                        lines.Add(new("", box, ink));
                        continue;
                    }
                    var line = CachedLine.Reuse(previous, pixels, info, pitch, box);
                    if (line != null)
                    {
                        next.Add(line);
                        reused++;
                    }
                    else
                    {
                        using var row = new SKBitmap();
                        if (!image.ExtractSubset(row, box)) { rejected++; lines.Add(new("", box)); continue; }
                        line = new CachedLine(row.Copy() ?? throw new InvalidOperationException());
                        next.Add(line);
                        inferred++;
                        line.Reading = recognize(line.Crop, token) with { Sample = ++sample };
                        line.CanReview = true;
                        line.PlayerBody = playerBody && (ink.Self || ink.Header is ChatHeader.Team or ChatHeader.All);
                    }
                    if (line.Reading.Text.Length == 0) rejected++;
                    lines.Add(line.Reading with { Bounds = box, Ink = ink, HeaderInk = headerInk });
                }
                token.ThrowIfCancellationRequested();
                var result = new OcrScan(lines.ToArray(), candidates, reused, inferred, filtered, rejected);
                // Only a fresh inference from this completed scan can be reviewed.
                foreach (var old in previous) old.CanReview = old.PlayerBody = false;
                (previous, next) = (next, previous);
                return result;
            }
            finally
            {
                GC.KeepAlive(image);
                // On failure discard the partial scan instead of replacing the last complete one.
                Release(next);
            }
        }
    }

    // Only the bottom physical crop can add a missing player row. It shares the
    // one contrast pass with repairs to an already parsed tail.
    internal (OcrScan, List<ChatLine>) RefineTail(OcrScan scan, List<ChatLine> rows, string? nickname,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (scan.Inferred == 0 || scan.Review != OcrReview.None || scan.Rows.Length == 0) return (scan, rows);

        lock (inference)
        {
            int index = scan.Rows.Length - 1, tail = rows.Count;
            var cached = previous.Count == 0 ? null : previous[^1];
            bool recover = cached is { CanReview: true, PlayerBody: true } &&
                cached.Reading.Sample == scan.Rows[index].Sample && MissingPlayer(scan.Rows[index], rows, out tail);
            if (!recover)
            {
                tail = rows.FindLastIndex(line => line.Eligible);
                if (tail < 0 || tail < rows.Count - 2) return (scan, rows);
                long source = ReviewSample(rows[tail], nickname);
                if (source == 0) return (scan, rows);
                index = Array.FindIndex(scan.Rows, row => row.Sample == source);
                if (index < 0) return (scan, rows);
                cached = previous.Find(line => line.CanReview && line.Reading.Sample == source);
            }
            if (cached == null) return (scan, rows);
            cached.CanReview = false;
            using var contrast = IncreaseContrast(cached.Crop);
            scan = scan with { Inferred = scan.Inferred + 1, Review = OcrReview.Failed };
            OcrRow second;
            try { second = recognize(contrast, token) with { Sample = ++sample }; }
            catch (Microsoft.ML.OnnxRuntime.OnnxRuntimeException) { return (scan, rows); }
            token.ThrowIfCancellationRequested();
            if (second.Text.Length == 0) return (scan, rows);
            scan = scan with { Review = OcrReview.Kept };
            if (second.Text == cached.Reading.Text) return (scan, rows);

            var alternative = (OcrRow[])scan.Rows.Clone();
            var original = alternative[index];
            alternative[index] = second with { Bounds = original.Bounds, Ink = original.Ink, HeaderInk = original.HeaderInk };
            var parsed = ChatParser.Parse(alternative);
            if (parsed.Count != (recover ? tail + 1 : rows.Count)) return (scan, rows);
            var next = parsed[tail];
            if (!next.Eligible || next.Evidence?.ExplicitChannel != true) return (scan, rows);
            OcrReview review = OcrReview.Body;
            if (recover)
            {
                if (!RecoveredPlayer(scan.Rows[index], alternative[index], next)) return (scan, rows);
            }
            else
            {
                var old = rows[tail];
                if (ChatTracker.NeedsChannelReview(old) || next.Channel != old.Channel)
                {
                    if (!ChatTracker.BetterChannel(old, next)) return (scan, rows);
                    review = OcrReview.Author;
                }
                else if (old.Speaker == next.Speaker)
                {
                    if (!ChatTracker.BetterBody(old, next)) return (scan, rows);
                }
                else
                {
                    if (old.Body != next.Body || !ChatTracker.BetterSpeaker(old, next, nickname)) return (scan, rows);
                    review = OcrReview.Author;
                }
            }
            for (int i = 0; i < rows.Count; i++)
                if (i != tail && (rows[i] != parsed[i] || rows[i].Eligible &&
                    ChatLine.NormalizeChannel(rows[i].Channel) == ChatLine.NormalizeChannel(next.Channel) &&
                    ChatTracker.NormalizeBody(rows[i].Body) == ChatTracker.NormalizeBody(next.Body)))
                    return (scan, rows);

            // Keep exactly the reading we chose, including its original spelling
            // and scores, on a subsequent pixel-identical scan of this crop.
            cached.Reading = second;
            if (scan.Rows[index].Text.Length == 0) scan = scan with { Rejected = scan.Rejected - 1 };
            return (scan with { Rows = alternative, Review = review }, parsed);
        }
    }

    static bool SentHeader(string text)
    {
        int close = text.AsSpan().IndexOfAny(")]】〉>");
        return close > 1 && close + 1 < text.Length && text[close + 1] != ':' &&
            (text[0], text[close]) is (('(', ')') or ('[', ']') or ('【', '】') or ('〈', '〉') or ('<', '>')) &&
            ChatLine.NormalizeChannel(text[1..close]) is "队伍" or "全体";
    }

    static bool MissingPlayer(OcrRow last, List<ChatLine> rows, out int tail)
    {
        tail = rows.Count;
        if (last.Text.Length == 0) return true;
        // A normal parsed player, a draft, and an excluded or unknown label
        // must never become a different message on the second pass.
        if (tail > 0 && rows[^1].Evidence?.SpeakerSample == last.Sample)
        {
            if (rows[^1].Body.Length != 0 || rows[^1].Speaker.Length == 0) return false;
            tail--;
        }
        string first = Language.Fingerprint(last.Text);
        return SentHeader(first) && (tail == rows.Count ? !first.Contains(':') : first.EndsWith(':'));
    }

    static bool RecoveredPlayer(OcrRow original, OcrRow second, ChatLine next)
    {
        if (next.Evidence?.SpeakerSample != second.Sample || !next.Speaker.Any(char.IsLetterOrDigit) ||
            !next.Body.Any(char.IsLetterOrDigit) || second.Scores is not { } scores ||
            scores.Length != second.Text.Length || scores.Any(score => !(score is > ChatTracker.WeakScore and <= 1)))
            return false;
        // Red is enemy all-chat. A blue sender can also be speaking in all-chat.
        if (original.Ink.Header == ChatHeader.All && ChatLine.NormalizeChannel(next.Channel) != "全体") return false;
        string candidate = Language.Fingerprint(second.Text);
        if (!SentHeader(candidate)) return false;
        if (original.Text.Length == 0) return true;
        string first = Language.Fingerprint(original.Text);
        // Repair a lost separator or missing body without rewriting any
        // already readable label, name or text.
        int colon = candidate.IndexOf(':');
        return colon > 0 && (first.EndsWith(':') ? candidate[..(colon + 1)] == first : candidate.Remove(colon, 1) == first);
    }

    static long ReviewSample(ChatLine line, string? nickname)
    {
        if (ChatTracker.NeedsChannelReview(line)) return line.Evidence?.SpeakerSample ?? 0;
        if (line.Evidence is not { ExplicitChannel: true } e ||
            e.Body.Length != line.Body.Length || e.Speaker.Length != line.Speaker.Length) return 0;
        long source = 0;
        for (int i = 0; i < e.Body.Length; i++)
        {
            if (!(e.Body[i] is >= 0 and <= ChatTracker.WeakScore) || !char.IsLetterOrDigit(line.Body[i])) continue;
            if (source != 0) return 0;
            source = e.BodySample(i);
        }
        for (int i = 0; i < e.Speaker.Length; i++)
        {
            if (!(e.Speaker[i] is >= 0 and <= ChatTracker.WeakScore) || !char.IsLetterOrDigit(line.Speaker[i])) continue;
            if (source != 0 || string.IsNullOrWhiteSpace(nickname) && !(line.ColorSelf && line.Speaker == "找"))
                return 0;
            source = e.SpeakerSample;
        }
        return source;
    }

    static SKBitmap IncreaseContrast(SKBitmap crop)
    {
        // Keep antialiased edges but suppress much of the moving, dark background.
        var pixels = crop.Pixels;
        for (int i = 0; i < pixels.Length; i++)
        {
            var p = pixels[i];
            byte gray = (byte)Math.Clamp((Math.Max(p.Red, Math.Max(p.Green, p.Blue)) - 96) * 2, 0, 255);
            pixels[i] = new(gray, gray, gray);
        }
        return new SKBitmap(crop.Width, crop.Height, SKColorType.Bgra8888, SKAlphaType.Opaque) { Pixels = pixels };
    }

    static void Release(List<CachedLine> rows)
    {
        foreach (var line in rows) line.Release();
        rows.Clear();
    }

    internal void ClearCache()
    {
        lock (inference) Release(previous);
    }

    public void Dispose()
    {
        lock (inference)
        {
            Release(previous);
            ocr?.Dispose();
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
