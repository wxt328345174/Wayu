using System.IO;
using System.Runtime.InteropServices;
using RapidOcrNet;
using SkiaSharp;

namespace Wayu;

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
        // CaptureScreen.Copy creates tightly packed BGRA on Windows. Subsets and imports may need conversion.
        ReadOnlySpan<SKColor> pixels = image.ColorType == SKColorType.Bgra8888 &&
            image.AlphaType == SKAlphaType.Opaque && image.RowBytes == w * 4
            ? MemoryMarshal.Cast<byte, SKColor>(image.GetPixelSpan()) : image.Pixels;
        var left = new int[h]; var right = new int[h];
        var runs = new (int End, bool IsBar)[w];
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
                left[y] = Math.Min(left[y], x); right[y] = x; hits++;
            }
            if (hits >= 3 && hits < w * .86)
            {
                if (first < 0) first = y;
                last = y;
            }
            else if (first >= 0 && (y == h || y - last > 1))
            {
                int ht = last - first + 1;
                if (ht >= 7 && ht <= MaxLineHeight)
                {
                    int pad = Math.Clamp(ht / 4, 2, 9);
                    int x0 = Math.Max(0, left[first..(last + 1)].Min() - pad);
                    int x1 = Math.Min(w, right[first..(last + 1)].Max() + pad + 1);
                    if (x1 - x0 >= ht * .65) boxes.Add(new(x0, Math.Max(0, first - pad), x1, Math.Min(h, last + 1 + pad)));
                }
                first = -1;
            }
        }
        GC.KeepAlive(image);
        return boxes;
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
        token.ThrowIfCancellationRequested();
        var boxes = Rows(image);
        candidates = boxes.Count;
        reused = 0;
        lock (ocr)
        {
            var next = new List<CachedLine>(Math.Min(MaxLines, candidates));
            try
            {
                var lines = new List<string>();
                foreach (var box in boxes.TakeLast(MaxLines))
                {
                    token.ThrowIfCancellationRequested();
                    using var row = new SKBitmap();
                    if (!image.ExtractSubset(row, box)) continue;
                    var line = new CachedLine(row.Copy() ?? throw new InvalidOperationException());
                    next.Add(line);
                    string? match = line.FindText(previous);
                    if (match != null) reused++;
                    line.Text = match ?? Recognize(line.Crop, token);
                    // Preserve every occurrence for parsing and ordered chat alignment.
                    if (line.Text.Length > 0) lines.Add(line.Text);
                }
                token.ThrowIfCancellationRequested();
                (previous, next) = (next, previous);
                return lines.ToArray();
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
