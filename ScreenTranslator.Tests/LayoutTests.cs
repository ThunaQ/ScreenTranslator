using System.Collections;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.Reflection;
using ScreenTranslator;

namespace ScreenTranslator.Tests
{
    public class TextLayoutTests
    {
        [Fact]
        public void GroupLines_ParagraphLines_BecomeOneBlock()
        {
            var lines = new List<(string, RectangleF)>
            {
                ("The quick brown fox jumps", new RectangleF(10, 10, 300, 20)),
                ("over the lazy dog.", new RectangleF(10, 34, 200, 20)),
            };

            var blocks = TextLayout.GroupLines(lines);

            Assert.Single(blocks);
            Assert.Equal("The quick brown fox jumps over the lazy dog.", blocks[0].Text);
            Assert.Equal(2, blocks[0].LineCount);
            Assert.Equal(new RectangleF(10, 10, 300, 44), blocks[0].Bounds);
        }

        [Fact]
        public void GroupLines_FarApartOrDifferentSize_AreSeparateBlocks()
        {
            var lines = new List<(string, RectangleF)>
            {
                ("Big title", new RectangleF(10, 10, 300, 40)),        // title: twice as tall
                ("Body text line", new RectangleF(10, 56, 300, 18)),
                ("Footer", new RectangleF(10, 200, 100, 18)),          // far below
                ("Button", new RectangleF(400, 200, 80, 18)),          // same row, to the right
            };

            var blocks = TextLayout.GroupLines(lines);

            Assert.Equal(4, blocks.Count);
        }

        [Fact]
        public void GroupLines_JoinsHyphenatedWord()
        {
            var lines = new List<(string, RectangleF)>
            {
                ("an automatic trans-", new RectangleF(0, 0, 200, 20)),
                ("lation tool", new RectangleF(0, 24, 120, 20)),
            };

            Assert.Equal("an automatic translation tool", TextLayout.GroupLines(lines)[0].Text);
        }

        [Fact]
        public void SplitTranslation_MatchingLineCount_ReturnsParts()
        {
            string[]? parts = TextLayout.SplitTranslation("Merhaba\n\nDünya \r\nTamam", 3);
            Assert.Equal(new[] { "Merhaba", "Dünya", "Tamam" }, parts);
        }

        [Fact]
        public void SplitTranslation_DifferentLineCount_ReturnsNull()
        {
            Assert.Null(TextLayout.SplitTranslation("Merhaba Dünya", 2));
        }

        [Fact]
        public void SampleColors_FindsBackgroundAndTextColour()
        {
            using var bitmap = new Bitmap(400, 80, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.Clear(Color.FromArgb(20, 40, 90));                  // dark blue background
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using var font = new Font("Segoe UI", 24, FontStyle.Bold);
                g.DrawString("Yellow text", font, new SolidBrush(Color.FromArgb(250, 220, 40)), 10, 10);
            }

            var block = new LayoutBlock { Bounds = new RectangleF(12, 16, 200, 36) };
            TextLayout.SampleColors(bitmap, new[] { block });

            Assert.InRange(block.Background.B, 80, 100);
            Assert.True(block.Foreground.R > 180 && block.Foreground.G > 150 && block.Foreground.B < 120,
                "text colour was " + block.Foreground);
        }
    }

    /// <summary>Runs the real Tesseract engine (no network) on pictures drawn here.</summary>
    public class OcrIntegrationTests
    {
        private static Bitmap Render(int width, int height, Color background, Color foreground, params (string Text, float Size, int X, int Y)[] items)
        {
            var bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using var g = Graphics.FromImage(bitmap);
            g.Clear(background);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            using var brush = new SolidBrush(foreground);
            foreach (var item in items)
            {
                using var font = new Font("Segoe UI", item.Size);
                g.DrawString(item.Text, font, brush, item.X, item.Y);
            }
            return bitmap;
        }

        [Fact]
        public async Task ReadSubtitle_FindsTextAndItsPlaceInAWideArea()
        {
            using var service = new TranslationService();
            using var area = Render(1600, 220, Color.FromArgb(30, 30, 30), Color.White,
                ("Where are you going tonight?", 30, 520, 120));

            var watch = Stopwatch.StartNew();
            SubtitleOcrResult first = await service.ReadSubtitleAsync(area, "eng");
            long firstMs = watch.ElapsedMilliseconds;

            watch.Restart();
            SubtitleOcrResult second = await service.ReadSubtitleAsync(area, "eng");
            long warmMs = watch.ElapsedMilliseconds;

            Console.WriteLine($"subtitle read: first {firstMs} ms, warm {warmMs} ms");

            Assert.True(second.HasBounds);
            Assert.Contains("going tonight", second.Text);
            Assert.InRange(second.X, 500, 560);      // text starts near x = 520 in the area
            Assert.InRange(second.Y, 110, 150);
            Assert.Equal(first.Text, second.Text);
        }

        [Fact]
        public void Layout_FindsBlocksWhereTheTextIs()
        {
            using var service = new TranslationService();
            using var picture = Render(900, 400, Color.White, Color.FromArgb(40, 40, 40),
                ("Settings", 26, 20, 20),
                ("Choose how the application starts and", 14, 20, 110),
                ("which language it uses for the interface.", 14, 20, 138),
                ("Save changes", 14, 600, 330));

            // RecognizeDetailed and BuildLayout are private: call them the way TranslateCaptureAsync does.
            var flags = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            MethodInfo recognize = typeof(TranslationService).GetMethod("RecognizeDetailed", flags)!;
            MethodInfo build = typeof(TranslationService).GetMethod("BuildLayout", flags)!;

            object?[] args = { picture, "eng", 0.0 };
            object output = recognize.Invoke(service, args)!;
            var blocks = (List<LayoutBlock>)build.Invoke(null, new[] { output, args[2], picture })!;

            foreach (var b in blocks)
                Console.WriteLine($"{b.Bounds} lines={b.LineCount} fg={b.Foreground} bg={b.Background} '{b.Text}'");

            Assert.Equal(3, blocks.Count);
            Assert.Contains("Settings", blocks[0].Text);
            Assert.Equal(2, blocks[1].LineCount);
            Assert.Contains("application starts and which language", blocks[1].Text);
            Assert.Contains("Save changes", blocks[2].Text);
            Assert.InRange(blocks[2].Bounds.X, 590, 620);
            Assert.InRange(blocks[2].Bounds.Y, 330, 350);
            Assert.True(blocks[0].Bounds.Height > blocks[1].LineHeight * 1.3, "title should be taller than body lines");
            Assert.True(TextLayout.Luminance(blocks[1].Background) > 230);
            Assert.True(TextLayout.Luminance(blocks[1].Foreground) < 100);
        }
    }
}
