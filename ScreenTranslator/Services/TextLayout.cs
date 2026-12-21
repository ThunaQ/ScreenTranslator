#nullable disable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace ScreenTranslator
{
    /// <summary>
    /// One piece of text in a screenshot (a paragraph, a button label, a title) and where it was found, so its
    /// translation can be drawn in the same place, in similar colours and size.
    /// </summary>
    public sealed class LayoutBlock
    {
        /// <summary>The original text, its lines joined into one line.</summary>
        public string Text = "";

        public string Translation = "";

        /// <summary>Where the text sits, in pixels of the captured picture.</summary>
        public RectangleF Bounds;

        /// <summary>Average height of one original line, in pixels of the captured picture.</summary>
        public float LineHeight;

        public int LineCount;

        /// <summary>Each original line and the height of its letters, used to work out the original font size.</summary>
        public List<(string Text, float Height)> Lines = new List<(string Text, float Height)>();

        public Color Background = Color.White;
        public Color Foreground = Color.Black;

        /// <summary>Share of the box covered by text strokes; bold text covers clearly more.</summary>
        public double InkRatio;

        public bool Bold;

        /// <summary>Average thickness of the letter strokes compared to the line height.</summary>
        public double StrokeRatio;

        /// <summary>
        /// How far the plain background around the text reaches on each side, in pixels: the room a longer
        /// translation may take without spilling out of its button, bar or panel. <see cref="Unbounded"/> = up to
        /// the edge of the picture.
        /// </summary>
        public float RoomLeft = Unbounded, RoomRight = Unbounded, RoomAbove = Unbounded, RoomBelow = Unbounded;

        public const float Unbounded = 100000f;

        internal RectangleF LastLine;
        internal string LastLineText = "";
    }

    public static class TextLayout
    {
        /// <summary>
        /// Puts lines that belong together (one under the other, similar size, overlapping sideways) into one block.
        /// Lines must come in reading order, as Tesseract gives them.
        /// </summary>
        public static List<LayoutBlock> GroupLines(IReadOnlyList<(string Text, RectangleF Bounds)> lines)
        {
            var blocks = new List<LayoutBlock>();
            LayoutBlock current = null;
            float heightSum = 0;

            foreach (var (text, bounds) in lines)
            {
                if (string.IsNullOrWhiteSpace(text) || bounds.Width <= 0 || bounds.Height <= 0)
                    continue;

                string line = text.Trim();

                if (current != null && BelongsTogether(current.LastLine, current.LastLineText, bounds))
                {
                    bool hyphenated = current.Text.Length > 1
                                      && current.Text.EndsWith("-")
                                      && char.IsLetter(current.Text[current.Text.Length - 2])
                                      && char.IsLower(line[0]);

                    current.Text = hyphenated
                        ? current.Text.Substring(0, current.Text.Length - 1) + line   // "trans-" + "lation"
                        : current.Text + " " + line;

                    current.Bounds = RectangleF.Union(current.Bounds, bounds);
                    current.LineCount++;
                    heightSum += bounds.Height;
                }
                else
                {
                    current = new LayoutBlock { Text = line, Bounds = bounds, LineCount = 1 };
                    blocks.Add(current);
                    heightSum = bounds.Height;
                }

                current.Lines.Add((line, bounds.Height));
                current.LastLine = bounds;
                current.LastLineText = line;
                current.LineHeight = heightSum / current.LineCount;
            }

            return blocks;
        }

        private static bool BelongsTogether(RectangleF previous, string previousText, RectangleF line)
        {
            float height = Math.Max(previous.Height, line.Height);
            float gap = line.Top - previous.Bottom;
            if (gap > height * 0.8f || gap < -height * 0.5f)
                return false; // too far below, or on the same row (a separate column or label)

            float ratio = line.Height / previous.Height;
            if (ratio < 0.65f || ratio > 1.55f)
                return false; // a title over body text is two blocks

            float overlap = Math.Min(previous.Right, line.Right) - Math.Max(previous.Left, line.Left);
            if (overlap < Math.Min(previous.Width, line.Width) * 0.3f)
                return false;

            // A paragraph only wraps to the next line once a line is full. A short line of one or two words, or one
            // much shorter than the next, is a list item or a label on its own ("Sounds" over "Privacy").
            bool hyphenated = previousText.EndsWith("-");
            int words = previousText.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Length;
            if (!hyphenated && (words < 3 || previous.Width < line.Width * 0.6f))
                return false;

            return true;
        }


        /// <summary>Joins the block texts with line breaks, one block per line, for a single translation request.</summary>
        public static string JoinForTranslation(IReadOnlyList<LayoutBlock> blocks)
        {
            var builder = new StringBuilder();
            for (int i = 0; i < blocks.Count; i++)
            {
                if (i > 0) builder.Append('\n');
                builder.Append(blocks[i].Text.Replace('\n', ' '));
            }
            return builder.ToString();
        }

        /// <summary>
        /// Splits a translation of <see cref="JoinForTranslation"/> back into one piece per block. Returns null when
        /// the line count changed on the way (the engine merged or split lines), so each block must be sent alone.
        /// </summary>
        public static string[] SplitTranslation(string translation, int blockCount)
        {
            if (translation == null)
                return null;

            var parts = new List<string>();
            foreach (string part in translation.Replace("\r\n", "\n").Split('\n'))
            {
                if (part.Trim().Length > 0)
                    parts.Add(part.Trim());
            }

            return parts.Count == blockCount ? parts.ToArray() : null;
        }

        // ------------------------------------------------------------------
        // Colours
        // ------------------------------------------------------------------

        /// <summary>Reads each block's background and text colour from the captured picture.</summary>
        public static void SampleColors(Bitmap picture, IReadOnlyList<LayoutBlock> blocks)
        {
            if (blocks.Count == 0)
                return;

            var data = picture.LockBits(new Rectangle(0, 0, picture.Width, picture.Height),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            try
            {
                int stride = data.Stride;
                var raw = new byte[Math.Abs(stride) * picture.Height];
                Marshal.Copy(data.Scan0, raw, 0, raw.Length);

                foreach (LayoutBlock block in blocks)
                    SampleBlock(raw, stride, picture.Width, picture.Height, block);
            }
            finally
            {
                picture.UnlockBits(data);
            }
        }

        private static void SampleBlock(byte[] raw, int stride, int width, int height, LayoutBlock block)
        {
            var inner = Rectangle.Intersect(Rectangle.Round(block.Bounds), new Rectangle(0, 0, width, height));
            if (inner.Width <= 0 || inner.Height <= 0)
                return;

            // Background: the most common colour in a thin ring just outside the text, which is nearly always
            // plain background even when a letter touches the box.
            var ring = new List<Color>();
            for (int distance = 2; distance <= 4; distance++)
            {
                var r = Rectangle.Inflate(inner, distance, distance);
                for (int x = r.Left; x < r.Right; x += 2)
                {
                    AddPixel(raw, stride, width, height, x, r.Top, ring);
                    AddPixel(raw, stride, width, height, x, r.Bottom - 1, ring);
                }
                for (int y = r.Top; y < r.Bottom; y += 2)
                {
                    AddPixel(raw, stride, width, height, r.Left, y, ring);
                    AddPixel(raw, stride, width, height, r.Right - 1, y, ring);
                }
            }

            // The box itself also counts: text covers only a small part of it.
            var inside = new List<Color>();
            int step = Math.Max(1, Math.Min(inner.Width, inner.Height) / 24);
            for (int y = inner.Top; y < inner.Bottom; y += step)
                for (int x = inner.Left; x < inner.Right; x += step)
                    AddPixel(raw, stride, width, height, x, y, inside);

            Color background = DominantColor(ring.Count >= 8 ? ring : inside);

            // Text: the pixels inside the box that differ most from the background.
            var candidates = new List<(Color Color, int Distance)>();
            foreach (Color c in inside)
            {
                int d = Distance(c, background);
                if (d > 60)
                    candidates.Add((c, d));
            }

            Color foreground;
            if (candidates.Count == 0)
            {
                foreground = Luminance(background) > 140 ? Color.Black : Color.White;
            }
            else
            {
                candidates.Sort((a, b) => b.Distance.CompareTo(a.Distance));
                int take = Math.Max(1, candidates.Count / 3); // the strongest third: stroke centres, not anti-aliasing
                long r = 0, g = 0, b = 0;
                for (int i = 0; i < take; i++)
                {
                    r += candidates[i].Color.R;
                    g += candidates[i].Color.G;
                    b += candidates[i].Color.B;
                }
                foreground = Color.FromArgb((int)(r / take), (int)(g / take), (int)(b / take));
            }

            // Never draw unreadable text: fall back to black or white when the two are too close.
            if (Math.Abs(Luminance(foreground) - Luminance(background)) < 90)
                foreground = Luminance(background) > 140 ? Color.Black : Color.White;

            TightenToInk(raw, stride, width, height, block, inner, background);
            MeasureRoom(raw, stride, width, height, block, background);

            block.InkRatio = inside.Count == 0 ? 0 : candidates.Count / (double)inside.Count;
            block.StrokeRatio = MeasureStroke(raw, stride, width, height, block, background);
            block.Bold = block.StrokeRatio > BoldStrokeRatio;
            block.Background = background;
            block.Foreground = foreground;
        }

        /// <summary>
        /// Tesseract's boxes are a few pixels loose and not always centred on the letters. Shrinks (or slightly grows)
        /// the block to the pixels that really differ from the background, so the translation lands exactly on the text.
        /// </summary>
        private static void TightenToInk(byte[] raw, int stride, int width, int height, LayoutBlock block, Rectangle inner, Color background)
        {
            var area = Rectangle.Intersect(Rectangle.Inflate(inner, 2, 2), new Rectangle(0, 0, width, height));
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;

            for (int y = area.Top; y < area.Bottom; y++)
            {
                int rowStart = y * stride;
                for (int x = area.Left; x < area.Right; x++)
                {
                    int i = rowStart + x * 3;
                    int d = Math.Abs(raw[i + 2] - background.R) + Math.Abs(raw[i + 1] - background.G) + Math.Abs(raw[i] - background.B);
                    if (d <= 90) continue;

                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }

            if (maxX < 0)
                return;

            var ink = new RectangleF(minX, minY, maxX - minX + 1, maxY - minY + 1);

            // Only trust it when it still looks like the same text (not a stray edge of a button or picture).
            if (ink.Width < inner.Width * 0.5f || ink.Height < inner.Height * 0.4f)
                return;

            if (block.LineCount == 1)
            {
                block.LineHeight = ink.Height;
                if (block.Lines.Count == 1)
                    block.Lines[0] = (block.Lines[0].Text, ink.Height);
            }

            block.Bounds = ink;
        }

        /// <summary>
        /// Walks outward from each side of the text across the plain background until something else starts (the edge
        /// of a button, another piece of text, a picture). A longer translation may use that room and no more.
        /// </summary>
        private static void MeasureRoom(byte[] raw, int stride, int width, int height, LayoutBlock block, Color background)
        {
            var box = Rectangle.Round(block.Bounds);
            box.Intersect(new Rectangle(0, 0, width, height));
            if (box.Width <= 0 || box.Height <= 0)
                return;

            bool Plain(int x, int y)
            {
                int i = y * stride + x * 3;
                return Math.Abs(raw[i + 2] - background.R) + Math.Abs(raw[i + 1] - background.G) + Math.Abs(raw[i] - background.B) <= 45;
            }

            // Three probes per side (a quarter, the middle, three quarters); the nearest obstacle counts.
            int[] rows = { box.Top + box.Height / 4, box.Top + box.Height / 2, box.Top + box.Height * 3 / 4 };
            int[] cols = { box.Left + box.Width / 4, box.Left + box.Width / 2, box.Left + box.Width * 3 / 4 };

            float Walk(int startOffset, int limit, Func<int, int, bool> plainAt, int[] probes)
            {
                int nearest = int.MaxValue;
                bool hitEdge = true;
                foreach (int probe in probes)
                {
                    int steps = 0;
                    while (startOffset + steps < limit && plainAt(probe, startOffset + steps))
                        steps++;

                    if (startOffset + steps < limit)
                        hitEdge = false;
                    nearest = Math.Min(nearest, steps);
                }

                // Reaching the edge of the picture on every probe means the room is not really known: no limit.
                return hitEdge ? LayoutBlock.Unbounded : Math.Max(0, nearest - 3);
            }

            // Start two pixels out, past the anti-aliased edge of the letters.
            block.RoomRight = Walk(0, width - (box.Right + 2), (y, s) => Plain(box.Right + 2 + s, y), rows);
            block.RoomLeft = Walk(0, box.Left - 2, (y, s) => Plain(box.Left - 3 - s, y), rows);
            block.RoomBelow = Walk(0, height - (box.Bottom + 2), (x, s) => Plain(x, box.Bottom + 2 + s), cols);
            block.RoomAbove = Walk(0, box.Top - 2, (x, s) => Plain(x, box.Top - 3 - s), cols);
        }

        private const double BoldStrokeRatio = 0.15; // measured: regular stems <= 0.12 of the line height, bold >= 0.19

        /// <summary>
        /// How thick the letters are: the typical width of a vertical stroke (the median horizontal run of ink),
        /// compared to the line height. Bold text has clearly thicker stems at any size.
        /// </summary>
        private static double MeasureStroke(byte[] raw, int stride, int width, int height, LayoutBlock block, Color background)
        {
            var box = Rectangle.Round(block.Bounds);
            box.Intersect(new Rectangle(0, 0, width, height));
            if (box.Width <= 0 || box.Height <= 0 || block.LineHeight <= 0)
                return 0;

            var runs = new List<int>();
            int rowStep = Math.Max(1, box.Height / 40);
            for (int y = box.Top; y < box.Bottom; y += rowStep)
            {
                int run = 0;
                for (int x = box.Left; x < box.Right; x++)
                {
                    int i = y * stride + x * 3;
                    int d = Math.Abs(raw[i + 2] - background.R) + Math.Abs(raw[i + 1] - background.G) + Math.Abs(raw[i] - background.B);
                    if (d > 150)
                    {
                        run++;
                    }
                    else if (run > 0)
                    {
                        runs.Add(run);
                        run = 0;
                    }
                }
                if (run > 0)
                    runs.Add(run);
            }

            if (runs.Count < 6)
                return 0;

            runs.Sort();
            return runs[runs.Count / 2] / (double)block.LineHeight;
        }

        private static void AddPixel(byte[] raw, int stride, int width, int height, int x, int y, List<Color> into)
        {
            if (x < 0 || y < 0 || x >= width || y >= height)
                return;

            int i = y * stride + x * 3; // B, G, R
            into.Add(Color.FromArgb(raw[i + 2], raw[i + 1], raw[i]));
        }

        private static Color DominantColor(List<Color> colors)
        {
            if (colors.Count == 0)
                return Color.White;

            // Group by a coarse colour (4 bits per channel) and average the largest group.
            var groups = new Dictionary<int, (int Count, long R, long G, long B)>();
            foreach (Color c in colors)
            {
                int key = ((c.R >> 4) << 8) | ((c.G >> 4) << 4) | (c.B >> 4);
                groups.TryGetValue(key, out var g);
                groups[key] = (g.Count + 1, g.R + c.R, g.G + c.G, g.B + c.B);
            }

            var best = (Count: 0, R: 0L, G: 0L, B: 0L);
            foreach (var g in groups.Values)
                if (g.Count > best.Count) best = g;

            return Color.FromArgb((int)(best.R / best.Count), (int)(best.G / best.Count), (int)(best.B / best.Count));
        }

        private static int Distance(Color a, Color b) =>
            Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);

        public static int Luminance(Color c) => (77 * c.R + 150 * c.G + 29 * c.B) >> 8;
    }
}
