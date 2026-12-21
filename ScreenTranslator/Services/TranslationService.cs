#nullable disable
using GTranslate.Translators;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Tesseract;

namespace ScreenTranslator
{
    public enum TranslationStatus
    {
        Success,
        NoText,
        LanguageDataMissing,
        OcrFailed,
        TranslationFailed
    }

    public class TranslationResult
    {
        public string ExtractedText { get; set; } = "";
        public string TranslatedText { get; set; } = "";
        public TranslationStatus Status { get; set; } = TranslationStatus.NoText;

        /// <summary>User-facing explanation when Status is not Success.</summary>
        public string Message { get; set; } = "";

        public string EngineUsed { get; set; } = "";

        /// <summary>Each piece of text with its place and translation; set only when a layout was asked for.</summary>
        public List<LayoutBlock> Blocks { get; set; }

        public bool HasContent => Status == TranslationStatus.Success && !string.IsNullOrWhiteSpace(TranslatedText);
    }

    public class TranslationService : IDisposable
    {
        /// <summary>Words Tesseract is less sure about than this are dropped as noise.</summary>
        public const float MinWordConfidence = 35f;

        private const int MaxTranslateLength = 4500;
        private const int ImagePadding = 24;

        private readonly SemaphoreSlim ocrLock = new SemaphoreSlim(1, 1);
        private readonly GoogleTranslator googleTranslator = new GoogleTranslator();
        private readonly YandexTranslator yandexTranslator = new YandexTranslator();

        private TesseractEngine ocrEngine;
        private string ocrEngineLang;

        private readonly SemaphoreSlim subtitleLock = new SemaphoreSlim(1, 1);
        private TesseractEngine subtitleEngine;
        private string subtitleEngineLang;

        public static string TessDataPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tessdata");

        public static bool IsLanguageDataInstalled(string tessLang) =>
            File.Exists(Path.Combine(TessDataPath, tessLang + ".traineddata"));

        // ------------------------------------------------------------------
        // Public entry point
        // ------------------------------------------------------------------

        public async Task<TranslationResult> TranslateCaptureAsync(
            Bitmap capturedImage, string sourceLang, string targetLang, string tessLang, string selectedApi, bool autoDetectSource = false,
            bool withLayout = false)
        {
            var result = new TranslationResult();

            string ocrLanguages = ResolveOcrLanguages(tessLang, autoDetectSource, out string missingLang);
            if (ocrLanguages == null)
            {
                result.Status = TranslationStatus.LanguageDataMissing;
                AppLog.Write("Missing traineddata: " + missingLang);
                result.Message = Loc.T("err.nodata", missingLang);
                return result;
            }

            string extractedText;
            List<LayoutBlock> blocks = null;
            try
            {
                extractedText = await Task.Run(() =>
                {
                    if (!withLayout)
                        return RecognizeText(capturedImage, ocrLanguages);

                    OcrOutput output = RecognizeDetailed(capturedImage, ocrLanguages, out double scale);
                    if (output == null)
                        return "";

                    blocks = BuildLayout(output, scale, capturedImage);
                    return output.Text;
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ScreenTranslator] OCR failed: {ex}");
                AppLog.Write("OCR failed: " + ex);
                result.Status = TranslationStatus.OcrFailed;
                result.Message = Loc.T("err.ocr", ex.GetType().Name);
                return result;
            }

            result.ExtractedText = extractedText;

            if (!extractedText.Any(char.IsLetterOrDigit))
            {
                result.Status = TranslationStatus.NoText;
                result.Message = Loc.T("err.notext");
                return result;
            }

            string textToTranslate = TrimForTranslation(extractedText);
            string effectiveSourceLang = autoDetectSource ? null : sourceLang;

            if (blocks != null && blocks.Count > 0)
            {
                try
                {
                    result.EngineUsed = await TranslateBlocksAsync(blocks, targetLang, effectiveSourceLang, selectedApi).ConfigureAwait(false);
                    result.Blocks = blocks;
                    result.TranslatedText = string.Join("\n", blocks.Select(b => b.Translation));
                    result.Status = TranslationStatus.Success;
                    return result;
                }
                catch (Exception ex)
                {
                    // Both engines already failed: asking again as plain text would only make the user wait longer.
                    AppLog.Write("Layout translation failed: " + ex);
                    result.Status = TranslationStatus.TranslationFailed;
                    result.Message = Loc.T("err.network");
                    return result;
                }
            }

            try
            {
                var (translated, engine) = await TranslateWithFallbackAsync(textToTranslate, targetLang, effectiveSourceLang, selectedApi)
                    .ConfigureAwait(false);

                result.TranslatedText = translated;
                result.EngineUsed = engine;
                result.Status = TranslationStatus.Success;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ScreenTranslator] Translation failed: {ex}");
                AppLog.Write("Translation failed: " + ex);
                result.Status = TranslationStatus.TranslationFailed;
                result.Message = Loc.T("err.network");
            }

            return result;
        }

        /// <summary>Turns the OCR lines into blocks in captured-picture pixels and reads their colours.</summary>
        private static List<LayoutBlock> BuildLayout(OcrOutput output, double scale, Bitmap picture)
        {
            var lines = new List<(string Text, RectangleF Bounds)>();
            foreach (var (text, bounds) in output.Lines)
            {
                if (bounds.Width <= 0 || bounds.Height <= 0)
                    continue;

                lines.Add((text, new RectangleF(
                    (float)((bounds.X1 - ImagePadding) / scale),
                    (float)((bounds.Y1 - ImagePadding) / scale),
                    (float)(bounds.Width / scale),
                    (float)(bounds.Height / scale))));
            }

            List<LayoutBlock> blocks = TextLayout.GroupLines(lines);
            TextLayout.SampleColors(picture, blocks);
            return blocks;
        }

        /// <summary>
        /// Translates every block. All blocks go in one request, one per line; if the engine changed the number of
        /// lines, each block is translated on its own (a few at a time).
        /// </summary>
        private async Task<string> TranslateBlocksAsync(List<LayoutBlock> blocks, string targetLang, string sourceLang, string api)
        {
            string joined = TextLayout.JoinForTranslation(blocks);
            string engineUsed = "";

            if (joined.Length <= MaxTranslateLength)
            {
                var (translated, engine) = await TranslateWithFallbackAsync(joined, targetLang, sourceLang, api).ConfigureAwait(false);
                string[] parts = blocks.Count == 1 ? new[] { translated.Trim() } : TextLayout.SplitTranslation(translated, blocks.Count);
                if (parts != null)
                {
                    for (int i = 0; i < blocks.Count; i++)
                        blocks[i].Translation = parts[i];
                    return engine;
                }
                engineUsed = engine;
            }

            using (var gate = new SemaphoreSlim(4))
            {
                await Task.WhenAll(blocks.Select(async block =>
                {
                    await gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        var (translated, engine) = await TranslateWithFallbackAsync(TrimForTranslation(block.Text), targetLang, sourceLang, api)
                            .ConfigureAwait(false);
                        block.Translation = translated.Trim();
                        engineUsed = engine;
                    }
                    finally
                    {
                        gate.Release();
                    }
                })).ConfigureAwait(false);
            }

            return engineUsed;
        }

        // ------------------------------------------------------------------
        // Translation
        // ------------------------------------------------------------------

        private async Task<(string Text, string Engine)> TranslateWithFallbackAsync(
            string text, string targetLang, string sourceLang, string preferredApi, TimeSpan? timeout = null)
        {
            string[] order = preferredApi == "Yandex" ? new[] { "Yandex", "Google" } : new[] { "Google", "Yandex" };
            Exception lastError = null;

            foreach (string engine in order)
            {
                try
                {
                    string translated = await WithTimeout(TranslateOnceAsync(engine, text, targetLang, sourceLang), timeout ?? TimeSpan.FromSeconds(15))
                        .ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(translated))
                        return (translated, engine);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    Debug.WriteLine($"[ScreenTranslator] {engine} failed: {ex.Message}");
                }
            }

            throw lastError ?? new InvalidOperationException("The translation service returned an empty result.");
        }

        private async Task<string> TranslateOnceAsync(string engine, string text, string targetLang, string sourceLang)
        {
            if (engine == "Yandex")
            {
                var translation = await yandexTranslator.TranslateAsync(text, targetLang, sourceLang).ConfigureAwait(false);
                return translation.Translation;
            }
            else
            {
                var translation = await googleTranslator.TranslateAsync(text, targetLang, sourceLang).ConfigureAwait(false);
                return translation.Translation;
            }
        }

        private static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan timeout)
        {
            Task finished = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);
            if (finished != task)
                throw new TimeoutException("The translation service did not respond in time.");

            return await task.ConfigureAwait(false);
        }

        private static string TrimForTranslation(string text)
        {
            if (text.Length <= MaxTranslateLength)
                return text;

            int cut = text.LastIndexOfAny(new[] { '.', '!', '?', '\n' }, MaxTranslateLength - 1);
            return cut > MaxTranslateLength / 2 ? text.Substring(0, cut + 1) : text.Substring(0, MaxTranslateLength);
        }

        // ------------------------------------------------------------------
        // OCR orchestration
        // ------------------------------------------------------------------

        private sealed class OcrOutput
        {
            public string Text = "";
            public double MeanConfidence;
            public int CharCount;
            public bool HasBounds;
            public int MinX, MinY, MaxX, MaxY; // union of the kept lines, in processed-image pixels
            // Lines cut at wide gaps, for the in-place layout; padded processed-image pixels.
            public List<(string Text, Tesseract.Rect Bounds)> Lines = new List<(string Text, Tesseract.Rect Bounds)>();

            // Rewards confident results but also longer ones, so a pass that kept three words
            // doesn't beat a pass that read the whole paragraph.
            public double Score => CharCount == 0 ? 0 : MeanConfidence * Math.Sqrt(CharCount);
        }

        private sealed class GrayImage
        {
            public byte[] Pixels;
            public int Width;
            public int Height;
            public double Scale; // processed width / original width
        }

        private static string ResolveOcrLanguages(string preferredTess, bool autoDetect, out string missing)
        {
            missing = null;

            if (!autoDetect)
            {
                if (!IsLanguageDataInstalled(preferredTess))
                {
                    missing = preferredTess;
                    return null;
                }
                return preferredTess;
            }

            // Auto-detect: the text could be in any language, so read with every installed language pack.
            var languages = new List<string>();
            if (IsLanguageDataInstalled(preferredTess))
                languages.Add(preferredTess);

            foreach (AppLanguage language in AppLanguages.All)
            {
                if (!languages.Contains(language.Tess) && IsLanguageDataInstalled(language.Tess))
                    languages.Add(language.Tess);
            }

            if (languages.Count == 0)
            {
                missing = preferredTess;
                return null;
            }

            return string.Join("+", languages);
        }

        private string RecognizeText(Bitmap source, string languages) =>
            RecognizeDetailed(source, languages, out _)?.Text ?? "";

        /// <summary>The best OCR pass, with its lines and where they are. <paramref name="scale"/> = processed / original width.</summary>
        private OcrOutput RecognizeDetailed(Bitmap source, string languages, out double scale)
        {
            ocrLock.Wait();
            try
            {
                TesseractEngine engine = GetOcrEngine(languages);

                GrayImage gray = ToUpscaledGray(source);
                scale = gray.Scale;
                if (IsDarkBackground(gray.Pixels))
                    Invert(gray.Pixels); // always hand Tesseract dark text on a light background
                StretchContrast(gray.Pixels);

                OcrOutput best = null;

                // Pass 1: clean grayscale, automatic layout.
                best = Better(best, RunVariant(engine, gray.Pixels, gray.Width, gray.Height, PageSegMode.Auto));
                if (IsGoodEnough(best)) return best;

                // Pass 2: locally thresholded (handles gradients, photos, uneven backgrounds).
                byte[] binary = AdaptiveThreshold(gray);
                best = Better(best, RunVariant(engine, binary, gray.Width, gray.Height, PageSegMode.SingleBlock));
                if (IsGoodEnough(best)) return best;

                // Pass 3: opposite polarity, in case the background guess was wrong.
                byte[] inverted = (byte[])gray.Pixels.Clone();
                Invert(inverted);
                best = Better(best, RunVariant(engine, inverted, gray.Width, gray.Height, PageSegMode.Auto));
                if (IsGoodEnough(best)) return best;

                // Pass 4: scattered text (buttons, labels) or a single tight line.
                PageSegMode lastMode = source.Height <= 80 ? PageSegMode.SingleLine : PageSegMode.SparseText;
                best = Better(best, RunVariant(engine, gray.Pixels, gray.Width, gray.Height, lastMode));

                if (best == null || IsLikelyNoise(best))
                    return null;

                return best;
            }
            finally
            {
                ocrLock.Release();
            }
        }

        private static OcrOutput Better(OcrOutput current, OcrOutput candidate)
        {
            if (candidate == null || candidate.CharCount == 0) return current;
            if (current == null) return candidate;
            return candidate.Score > current.Score ? candidate : current;
        }

        private static bool IsGoodEnough(OcrOutput output) =>
            output != null && output.CharCount >= 2 && output.MeanConfidence >= 78;

        private static bool IsLikelyNoise(OcrOutput output) =>
            output.MeanConfidence < 50 || (output.CharCount < 4 && output.MeanConfidence < 70);

        private TesseractEngine GetOcrEngine(string languages)
        {
            if (ocrEngine == null || ocrEngineLang != languages)
            {
                ocrEngine?.Dispose();
                ocrEngine = null;
                ocrEngine = CreateEngine(languages);
                ocrEngineLang = languages;
            }
            return ocrEngine;
        }

        /// <summary>
        /// Live subtitles get their own engine: a screen translation in another language no longer forces the engine
        /// to be rebuilt (a second or more) and the two never wait for each other.
        /// </summary>
        private TesseractEngine GetSubtitleEngine(string languages)
        {
            if (subtitleEngine == null || subtitleEngineLang != languages)
            {
                subtitleEngine?.Dispose();
                subtitleEngine = null;
                subtitleEngine = CreateEngine(languages);
                subtitleEngineLang = languages;
            }
            return subtitleEngine;
        }

        private static TesseractEngine CreateEngine(string languages)
        {
            var engine = new TesseractEngine(TessDataPath, languages, EngineMode.LstmOnly);

            // No character whitelist: with the LSTM engine it forces wrong guesses ("l" for "|", random
            // letters for symbols) instead of rejecting them, and it blocked every accented letter
            // outside Turkish.
            engine.SetVariable("user_defined_dpi", "300");
            engine.SetVariable("preserve_interword_spaces", "1");
            return engine;
        }

        private static OcrOutput RunVariant(TesseractEngine engine, byte[] pixels, int width, int height, PageSegMode mode, float minWordConfidence = MinWordConfidence)
        {
            using (Pix img = ToPaddedPix(pixels, width, height, ImagePadding))
            {
                return RunOcr(engine, img, mode, minWordConfidence);
            }
        }

        /// <summary>
        /// Writes the grayscale picture straight into a Leptonica image: no Bitmap, no PNG compression and no temp
        /// file, which used to take a good part of every read. Falls back to PNG if that ever fails.
        /// </summary>
        private static Pix ToPaddedPix(byte[] pixels, int width, int height, int padding)
        {
            int bw = width + padding * 2;
            int bh = height + padding * 2;
            Pix pix = null;

            try
            {
                pix = Pix.Create(bw, bh, 8);
                pix.XRes = 300;
                pix.YRes = 300;

                PixData data = pix.GetData();
                int rowBytes = data.WordsPerLine * 4;
                var row = new byte[rowBytes];

                for (int y = 0; y < bh; y++)
                {
                    for (int i = 0; i < rowBytes; i++)
                        row[i] = 255; // white margin: Tesseract reads text touching the image edge poorly

                    int sourceY = y - padding;
                    if (sourceY >= 0 && sourceY < height)
                    {
                        int source = sourceY * width;
                        // Leptonica keeps 8-bit pixels in 32-bit words, most significant byte first: on a
                        // little-endian machine pixel n lives at byte n ^ 3 of the line.
                        for (int x = 0; x < width; x++)
                            row[(x + padding) ^ 3] = pixels[source + x];
                    }

                    Marshal.Copy(row, 0, data.Data + y * rowBytes, rowBytes);
                }

                return pix;
            }
            catch (Exception ex)
            {
                pix?.Dispose();
                Debug.WriteLine($"[ScreenTranslator] Direct Pix failed, using PNG: {ex.Message}");
            }

            using (Bitmap bitmap = ToPaddedBitmap(pixels, width, height, padding))
            using (var stream = new MemoryStream())
            {
                bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                return Pix.LoadFromMemory(stream.ToArray());
            }
        }

        private static OcrOutput RunOcr(TesseractEngine engine, Pix img, PageSegMode mode, float minWordConfidence = MinWordConfidence)
        {
            using (var page = engine.Process(img, mode))
            {
                if (string.IsNullOrWhiteSpace(page.GetText()))
                    return new OcrOutput();

                using (var iter = page.GetIterator())
                {
                    if (iter == null)
                        return new OcrOutput();

                    var lines = new List<(string Text, Tesseract.Rect Bounds)>();
                    var lineWords = new List<string>();
                    double confidenceSum = 0;
                    int confidenceChars = 0;

                    // For the in-place layout a line is cut where its words are far apart: Tesseract often reads a
                    // label and a button on the same row as one line, but they are two separate places on screen.
                    var pieces = new List<(string Text, Tesseract.Rect Bounds)>();
                    var pieceWords = new List<string>();
                    Tesseract.Rect pieceBounds = default(Tesseract.Rect);

                    void FlushPiece()
                    {
                        if (pieceWords.Count > 0)
                        {
                            string piece = CleanLine(string.Join(" ", pieceWords));
                            if (piece.Length > 0 && IsReadableLine(piece))
                                pieces.Add((piece, pieceBounds));
                        }
                        pieceWords.Clear();
                    }

                    iter.Begin();
                    do
                    {
                        string word = iter.GetText(PageIteratorLevel.Word)?.Trim();
                        float confidence = iter.GetConfidence(PageIteratorLevel.Word);

                        if (IsUsableWord(word, confidence, minWordConfidence))
                        {
                            lineWords.Add(word);
                            confidenceSum += confidence * word.Length;
                            confidenceChars += word.Length;

                            if (iter.TryGetBoundingBox(PageIteratorLevel.Word, out Tesseract.Rect wordBounds) && wordBounds.Width > 0)
                            {
                                if (pieceWords.Count > 0)
                                {
                                    int gap = wordBounds.X1 - pieceBounds.X2;
                                    int height = Math.Max(pieceBounds.Height, wordBounds.Height);
                                    if (gap > height * 1.5 || gap < -height)
                                        FlushPiece();
                                }

                                pieceBounds = pieceWords.Count == 0
                                    ? wordBounds
                                    : Tesseract.Rect.FromCoords(
                                        Math.Min(pieceBounds.X1, wordBounds.X1), Math.Min(pieceBounds.Y1, wordBounds.Y1),
                                        Math.Max(pieceBounds.X2, wordBounds.X2), Math.Max(pieceBounds.Y2, wordBounds.Y2));
                                pieceWords.Add(word);
                            }
                        }

                        if (iter.IsAtFinalOf(PageIteratorLevel.TextLine, PageIteratorLevel.Word))
                        {
                            if (lineWords.Count > 0)
                            {
                                string line = CleanLine(string.Join(" ", lineWords));
                                if (line.Length > 0 && IsReadableLine(line))
                                {
                                    if (!iter.TryGetBoundingBox(PageIteratorLevel.TextLine, out Tesseract.Rect bounds))
                                        bounds = default(Tesseract.Rect);

                                    lines.Add((line, bounds));
                                }
                            }
                            lineWords.Clear();
                            FlushPiece();
                        }
                    }
                    while (iter.Next(PageIteratorLevel.Word));
                    FlushPiece();

                    string text = MergeLines(lines);

                    bool hasBounds = false;
                    int minX = int.MaxValue, minY = int.MaxValue, maxX = 0, maxY = 0;
                    foreach (var item in lines)
                    {
                        if (item.Bounds.Width <= 0 || item.Bounds.Height <= 0) continue;
                        hasBounds = true;
                        minX = Math.Min(minX, item.Bounds.X1);
                        minY = Math.Min(minY, item.Bounds.Y1);
                        maxX = Math.Max(maxX, item.Bounds.X2);
                        maxY = Math.Max(maxY, item.Bounds.Y2);
                    }

                    return new OcrOutput
                    {
                        Text = text,
                        CharCount = text.Count(char.IsLetterOrDigit),
                        MeanConfidence = confidenceChars == 0 ? 0 : confidenceSum / confidenceChars,
                        HasBounds = hasBounds,
                        MinX = minX,
                        MinY = minY,
                        MaxX = maxX,
                        MaxY = maxY,
                        Lines = pieces
                    };
                }
            }
        }

        // ------------------------------------------------------------------
        // Text clean-up
        // ------------------------------------------------------------------

        private static bool IsUsableWord(string word, float confidence, float minWordConfidence)
        {
            if (string.IsNullOrEmpty(word)) return false;
            if (!word.Any(char.IsLetterOrDigit)) return false;          // pure symbols are never text
            if (confidence < minWordConfidence) return false;
            if (word.Length == 1 && confidence < 60 && !char.IsDigit(word[0])) return false; // lone shaky glyph
            return true;
        }

        private static bool IsReadableLine(string line)
        {
            int total = 0, alphanumeric = 0;
            foreach (char c in line)
            {
                if (char.IsWhiteSpace(c)) continue;
                total++;
                if (char.IsLetterOrDigit(c)) alphanumeric++;
            }
            return total > 0 && alphanumeric / (double)total >= 0.55;
        }

        /// <summary>
        /// Gentle clean-up. It only normalises whitespace and quotes and trims stray border glyphs; it never
        /// deletes real words, numbers, accents or Cyrillic text.
        /// </summary>
        public static string CleanLine(string line)
        {
            line = line.Replace('\u2018', '\'').Replace('\u2019', '\'')
                       .Replace('\u201C', '"').Replace('\u201D', '"');
            line = Regex.Replace(line, @"[\u0000-\u001F\u007F]", " ");
            line = Regex.Replace(line, @"^[\|~_\\\^`\[\]{}]+\s*|\s*[\|~_\\\^`\[\]{}]+$", "");
            line = Regex.Replace(line, @"[ \t]+", " ").Trim();
            return line;
        }

        public static string MergeLines(List<(string Text, Tesseract.Rect Bounds)> lines)
        {
            if (lines.Count == 0)
                return "";

            var result = new StringBuilder(lines[0].Text);

            for (int i = 1; i < lines.Count; i++)
            {
                var previous = lines[i - 1];
                var current = lines[i];

                int referenceHeight = Math.Max(previous.Bounds.Height, current.Bounds.Height);
                int verticalGap = current.Bounds.Y1 - previous.Bounds.Y2;

                bool looksLikeNewBlock = referenceHeight > 0 && verticalGap > referenceHeight * 0.7;
                bool previousEndsSentence = Regex.IsMatch(previous.Text, @"[.!?:;…]$|[.!?]['""”’)]$");
                bool hyphenated = !looksLikeNewBlock
                                  && previous.Text.Length > 1
                                  && previous.Text.EndsWith("-")
                                  && char.IsLetter(previous.Text[previous.Text.Length - 2])
                                  && char.IsLower(current.Text[0]);

                if (hyphenated)
                {
                    result.Length -= 1;           // "trans-" + "lation" -> "translation"
                    result.Append(current.Text);
                }
                else if (previousEndsSentence || looksLikeNewBlock)
                {
                    result.Append('\n').Append(current.Text);
                }
                else
                {
                    result.Append(' ').Append(current.Text);
                }
            }

            return result.ToString();
        }

        // ------------------------------------------------------------------
        // Image preprocessing
        // ------------------------------------------------------------------

        private static double ChooseScale(int width, int height)
        {
            int longest = Math.Max(width, height);
            double scale = longest <= 800 ? 3.0 : longest <= 1400 ? 2.0 : longest <= 2200 ? 1.5 : 1.0;

            while (scale > 1.0 && (width * scale) * (height * scale) > 5_000_000)
                scale -= 0.25;

            return Math.Max(1.0, scale);
        }

        private static GrayImage ToUpscaledGray(Bitmap source, double? forcedScale = null)
        {
            double scale = forcedScale ?? ChooseScale(source.Width, source.Height);
            int w = Math.Max(1, (int)Math.Round(source.Width * scale));
            int h = Math.Max(1, (int)Math.Round(source.Height * scale));

            using (var scaled = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(scaled))
                using (var attributes = new System.Drawing.Imaging.ImageAttributes())
                {
                    attributes.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY);
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                    g.DrawImage(source, new Rectangle(0, 0, w, h), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
                }

                var data = scaled.LockBits(new Rectangle(0, 0, w, h),
                    System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                try
                {
                    int stride = data.Stride;
                    var raw = new byte[Math.Abs(stride) * h];
                    Marshal.Copy(data.Scan0, raw, 0, raw.Length);

                    var pixels = new byte[w * h];
                    for (int y = 0; y < h; y++)
                    {
                        int rowStart = y * stride;
                        int outStart = y * w;
                        for (int x = 0; x < w; x++)
                        {
                            int i = rowStart + x * 3; // B, G, R
                            pixels[outStart + x] = (byte)((29 * raw[i] + 150 * raw[i + 1] + 77 * raw[i + 2]) >> 8);
                        }
                    }

                    return new GrayImage { Pixels = pixels, Width = w, Height = h, Scale = (double)w / source.Width };
                }
                finally
                {
                    scaled.UnlockBits(data);
                }
            }
        }

        private static Bitmap ToPaddedBitmap(byte[] pixels, int width, int height, int padding)
        {
            int bw = width + padding * 2;
            int bh = height + padding * 2;

            var bitmap = new Bitmap(bw, bh, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            var data = bitmap.LockBits(new Rectangle(0, 0, bw, bh),
                System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            try
            {
                int stride = data.Stride;
                var buffer = new byte[Math.Abs(stride) * bh];
                for (int i = 0; i < buffer.Length; i++)
                    buffer[i] = 255; // white margin: Tesseract reads text touching the image edge poorly

                for (int y = 0; y < height; y++)
                {
                    int rowStart = (y + padding) * stride + padding * 3;
                    int srcStart = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        byte v = pixels[srcStart + x];
                        int o = rowStart + x * 3;
                        buffer[o] = v;
                        buffer[o + 1] = v;
                        buffer[o + 2] = v;
                    }
                }

                Marshal.Copy(buffer, 0, data.Scan0, buffer.Length);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            bitmap.SetResolution(300, 300);
            return bitmap;
        }

        private static bool IsDarkBackground(byte[] pixels)
        {
            var histogram = new int[256];
            foreach (byte p in pixels) histogram[p]++;

            int threshold = ComputeOtsuThreshold(histogram, pixels.Length);

            long dark = 0;
            for (int t = 0; t <= threshold; t++) dark += histogram[t];

            // The background is the larger of the two groups.
            return dark > pixels.Length / 2;
        }

        private static void Invert(byte[] pixels)
        {
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = (byte)(255 - pixels[i]);
        }

        private static void StretchContrast(byte[] pixels)
        {
            var histogram = new int[256];
            foreach (byte p in pixels) histogram[p]++;

            long lowTarget = pixels.Length / 100;
            long highTarget = pixels.Length - lowTarget;
            long cumulative = 0;
            int low = 0, high = 255;
            bool lowFound = false;

            for (int v = 0; v < 256; v++)
            {
                cumulative += histogram[v];
                if (!lowFound && cumulative > lowTarget) { low = v; lowFound = true; }
                if (cumulative >= highTarget) { high = v; break; }
            }

            if (high - low < 8)
                return; // practically flat: nothing to stretch

            double factor = 255.0 / (high - low);
            for (int i = 0; i < pixels.Length; i++)
            {
                double v = (pixels[i] - low) * factor;
                pixels[i] = (byte)(v < 0 ? 0 : v > 255 ? 255 : v);
            }
        }

        /// <summary>Local mean thresholding via an integral image: a pixel is ink when it is clearly darker than its surroundings.</summary>
        private static byte[] AdaptiveThreshold(GrayImage image)
        {
            int w = image.Width, h = image.Height;
            byte[] src = image.Pixels;
            int stride = w + 1;

            var integral = new long[stride * (h + 1)];
            for (int y = 0; y < h; y++)
            {
                long rowSum = 0;
                for (int x = 0; x < w; x++)
                {
                    rowSum += src[y * w + x];
                    integral[(y + 1) * stride + (x + 1)] = integral[y * stride + (x + 1)] + rowSum;
                }
            }

            int radius = Math.Max(15, Math.Min(40, Math.Min(w, h) / 4));
            var result = new byte[w * h];

            for (int y = 0; y < h; y++)
            {
                int y0 = Math.Max(0, y - radius);
                int y1 = Math.Min(h - 1, y + radius);

                for (int x = 0; x < w; x++)
                {
                    int x0 = Math.Max(0, x - radius);
                    int x1 = Math.Min(w - 1, x + radius);

                    long sum = integral[(y1 + 1) * stride + (x1 + 1)]
                             - integral[y0 * stride + (x1 + 1)]
                             - integral[(y1 + 1) * stride + x0]
                             + integral[y0 * stride + x0];

                    double mean = (double)sum / ((x1 - x0 + 1) * (y1 - y0 + 1));
                    result[y * w + x] = src[y * w + x] < mean * 0.88 ? (byte)0 : (byte)255;
                }
            }

            return result;
        }

        public static int ComputeOtsuThreshold(int[] histogram, int totalPixels)
        {
            double sum = 0;
            for (int t = 0; t < 256; t++) sum += t * (double)histogram[t];

            double sumBackground = 0;
            long weightBackground = 0;
            double maxVariance = 0;
            int threshold = 128;

            for (int t = 0; t < 256; t++)
            {
                weightBackground += histogram[t];
                if (weightBackground == 0) continue;

                long weightForeground = totalPixels - weightBackground;
                if (weightForeground == 0) break;

                sumBackground += t * (double)histogram[t];
                double meanBackground = sumBackground / weightBackground;
                double meanForeground = (sum - sumBackground) / weightForeground;
                double diff = meanBackground - meanForeground;
                double variance = weightBackground * (double)weightForeground * diff * diff;

                if (variance > maxVariance)
                {
                    maxVariance = variance;
                    threshold = t;
                }
            }

            return threshold;
        }

        // ------------------------------------------------------------------
        // Subtitles
        // ------------------------------------------------------------------

        // Subtitles are held to a stricter standard than a screenshot: a wrong word on a subtitle is worse than a
        // missing one, because the nonsense then gets translated and shown on top of the video.
        private const float SubtitleMinWordConfidence = 50f;
        private const double SubtitleMinMeanConfidence = 62;

        /// <summary>Reads subtitle text from the user's subtitle area and reports where the text sits inside it.</summary>
        public Task<SubtitleOcrResult> ReadSubtitleAsync(Bitmap area, string tessLang)
        {
            if (!IsLanguageDataInstalled(tessLang))
                throw new FileNotFoundException("Text recognition data is missing.", tessLang + ".traineddata");

            return Task.Run(() => RecognizeSubtitle(area, tessLang));
        }

        public Task<(string Text, string Engine)> TranslateTextAsync(string text, string targetLang, string sourceLang, string preferredApi, TimeSpan? timeout = null) =>
            TranslateWithFallbackAsync(TrimForTranslation(text), targetLang, sourceLang, preferredApi, timeout);

        private SubtitleOcrResult RecognizeSubtitle(Bitmap area, string language)
        {
            subtitleLock.Wait();
            try
            {
                TesseractEngine engine = GetSubtitleEngine(language);

                // Subtitle text is big, so 1:1 is enough and much faster; only short areas get enlarged.
                GrayImage gray = ToUpscaledGray(area, area.Height < 140 ? 1.5 : 1.0);

                // Subtitles are bright text over moving video. Keep only the bright pixels and draw them as
                // black text on white: that removes the picture behind the text, which is what confuses OCR.
                byte[] mask = null;
                foreach (int threshold in new[] { 190, 230 })
                {
                    byte[] candidate = BrightTextMask(gray.Pixels, threshold, out double ratio);

                    if (ratio < 0.0015)
                        return new SubtitleOcrResult();   // almost nothing bright: no subtitle on screen

                    if (ratio <= 0.12)
                    {
                        mask = candidate;
                        break;
                    }
                }

                if (mask == null)
                    return new SubtitleOcrResult();       // bright everywhere (snow, sky): the mask would be meaningless

                mask = Thicken(mask, gray.Width, gray.Height);

                // Only the part of the area that actually holds bright pixels goes to Tesseract. The subtitle area is
                // usually much wider and taller than the text in it, and OCR time grows with the picture size.
                if (!FindInkBounds(mask, gray.Width, gray.Height, out int cropX, out int cropY, out int cropW, out int cropH))
                    return new SubtitleOcrResult();

                byte[] cropped = Crop(mask, gray.Width, cropX, cropY, cropW, cropH);

                OcrOutput output = RunVariant(engine, cropped, cropW, cropH, PageSegMode.SingleBlock, SubtitleMinWordConfidence);
                if (output == null || !output.HasBounds || output.MeanConfidence < SubtitleMinMeanConfidence)
                    return new SubtitleOcrResult();

                // Drop pieces that are not words or numbers (icon fragments, "G@whoop", stray symbols). If too much of
                // the read was junk, the whole read is junk: better to show nothing than a nonsense sentence.
                string cleaned = CleanSubtitleText(output.Text, out int totalTokens, out int keptTokens);
                if (keptTokens == 0 || keptTokens < totalTokens * 0.7 || cleaned.Count(char.IsLetterOrDigit) < 3)
                    return new SubtitleOcrResult();

                double scale = gray.Scale;
                float x = (float)Math.Max(0, (output.MinX - ImagePadding + cropX) / scale);
                float y = (float)Math.Max(0, (output.MinY - ImagePadding + cropY) / scale);
                float w = (float)Math.Max(1, (output.MaxX - output.MinX) / scale);
                float h = (float)Math.Max(1, (output.MaxY - output.MinY) / scale);

                return new SubtitleOcrResult
                {
                    Text = cleaned,
                    Confidence = output.MeanConfidence,
                    HasBounds = true,
                    X = x,
                    Y = y,
                    Width = w,
                    Height = h
                };
            }
            finally
            {
                subtitleLock.Release();
            }
        }

        /// <summary>Smallest box holding every black (text) pixel of the mask, plus a margin.</summary>
        private static bool FindInkBounds(byte[] mask, int width, int height, out int x, out int y, out int w, out int h)
        {
            int minX = width, minY = height, maxX = -1, maxY = -1;

            for (int row = 0; row < height; row++)
            {
                int start = row * width;
                for (int col = 0; col < width; col++)
                {
                    if (mask[start + col] != 0) continue;
                    if (col < minX) minX = col;
                    if (col > maxX) maxX = col;
                    if (row < minY) minY = row;
                    maxY = row;
                }
            }

            if (maxX < 0)
            {
                x = y = w = h = 0;
                return false;
            }

            const int margin = 10;
            x = Math.Max(0, minX - margin);
            y = Math.Max(0, minY - margin);
            w = Math.Min(width, maxX + margin + 1) - x;
            h = Math.Min(height, maxY + margin + 1) - y;
            return w > 0 && h > 0;
        }

        private static byte[] Crop(byte[] pixels, int width, int x, int y, int w, int h)
        {
            var result = new byte[w * h];
            for (int row = 0; row < h; row++)
                Buffer.BlockCopy(pixels, (y + row) * width + x, result, row * w, w);
            return result;
        }

        private static readonly char[] SubtitleEdgeChars =
        {
            '"', '\'', '\u201C', '\u201D', '\u2018', '\u2019', '(', ')', '[', ']', '.', ',', '!', '?', ';', ':',
            '\u2026', '-', '\u2013', '\u2014', '\u00BF', '\u00A1', '\u266A', '*'
        };

        private static string CleanSubtitleText(string text, out int totalTokens, out int keptTokens)
        {
            var kept = new List<string>();
            totalTokens = 0;

            foreach (string token in text.Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                totalTokens++;
                if (IsSubtitleToken(token))
                    kept.Add(token);
            }

            keptTokens = kept.Count;
            return string.Join(" ", kept);
        }

        /// <summary>A real subtitle token is a word (letters, apostrophes, hyphens) or a number. Mixed junk is not.</summary>
        private static bool IsSubtitleToken(string token)
        {
            string core = token.Trim(SubtitleEdgeChars);
            if (core.Length == 0)
                return false;

            bool word = core.All(c => char.IsLetter(c) || c == '\'' || c == '\u2019' || c == '-');
            bool number = core.All(c => char.IsDigit(c) || c == ',' || c == '.' || c == ':' || c == '%');
            return word || number;
        }

        private static byte[] BrightTextMask(byte[] gray, int threshold, out double ratio)
        {
            var mask = new byte[gray.Length];
            int count = 0;

            for (int i = 0; i < gray.Length; i++)
            {
                if (gray[i] >= threshold)
                {
                    mask[i] = 0;   // text: black
                    count++;
                }
                else
                {
                    mask[i] = 255; // everything else: white
                }
            }

            ratio = gray.Length == 0 ? 0 : count / (double)gray.Length;
            return mask;
        }

        /// <summary>Grows the black text by one pixel; thin bright strokes read much better that way.</summary>
        private static byte[] Thicken(byte[] source, int width, int height)
        {
            var result = new byte[source.Length];

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int i = y * width + x;
                    bool black = source[i] == 0
                                 || (x > 0 && source[i - 1] == 0)
                                 || (x < width - 1 && source[i + 1] == 0)
                                 || (y > 0 && source[i - width] == 0)
                                 || (y < height - 1 && source[i + width] == 0);
                    result[i] = black ? (byte)0 : (byte)255;
                }
            }

            return result;
        }

        public void Dispose()
        {
            subtitleLock.Wait(2000);
            try { subtitleEngine?.Dispose(); subtitleEngine = null; }
            finally { subtitleLock.Release(); }

            ocrLock.Wait(2000);
            try
            {
                ocrEngine?.Dispose();
                ocrEngine = null;
            }
            finally
            {
                ocrLock.Release();
            }

            (googleTranslator as IDisposable)?.Dispose();
            (yandexTranslator as IDisposable)?.Dispose();
        }
    }
}
