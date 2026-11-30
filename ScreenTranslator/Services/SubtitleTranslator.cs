#nullable disable
using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using WpfRect = System.Windows.Rect;

namespace ScreenTranslator
{
    /// <summary>Text found in the subtitle area and where it sits inside that area (in area pixels).</summary>
    public sealed class SubtitleOcrResult
    {
        public string Text = "";
        public bool HasBounds;
        public double Confidence;
        public float X, Y, Width, Height;
    }

    /// <summary>
    /// Live subtitle translation. While running it looks at the area the user chose a few times a second, reads the
    /// subtitle, translates it and shows the translation right above (or over) the original.
    ///
    /// Speed: reading and translating run side by side (the next look at the screen does not wait for the network),
    /// translations are cached, and a clean read is translated at once. A shaky read has to be seen twice before it
    /// is translated, so one-frame misreads never turn into nonsense sentences on screen.
    /// </summary>
    public sealed class SubtitleTranslator : IDisposable
    {
        private const int IntervalMs = 250;          // pause between looks at the screen
        private const int ForceRefreshMs = 2000;     // read again at least this often, even if the picture looks the same
        private const int MaxCache = 80;
        private const double SureConfidence = 88;    // reads at least this clean are translated immediately
        private const int BrightThreshold = 190;     // must match the bright-text mask used by the OCR
        private const int SignatureCols = 192;
        private const int SignatureRows = 40;

        private readonly TranslationService service;
        private readonly Dispatcher dispatcher;
        private readonly ConcurrentDictionary<string, string> cache = new ConcurrentDictionary<string, string>();
        private readonly object sync = new object();

        private CancellationTokenSource cts;
        private SubtitleOverlay overlay;

        // Shared between the reading loop and the translation tasks; guarded by sync.
        private int requestId;
        private string translatingText = "";
        private string shownSource = "";
        private string shownTranslation = "";
        private WpfRect latestOriginal;
        private WpfRect latestMonitor;
        private int translateFailures;

        // Only touched by the reading loop.
        private string pendingText = "";
        private int emptyReads;

        public SubtitleTranslator(TranslationService service, Dispatcher dispatcher)
        {
            this.service = service;
            this.dispatcher = dispatcher;
        }

        public bool IsRunning { get; private set; }

        /// <summary>Raised on the UI thread when translation stopped by itself; the argument explains why.</summary>
        public event Action<string> Stopped;

        /// <summary>Must be called on the UI thread.</summary>
        public bool Start(out string error)
        {
            error = null;
            if (IsRunning)
                return true;

            var window = new SubtitleOverlay();
            if (!window.Prepare())
            {
                window.Close();
                error = Loc.T("subtitle.err.unsupported");
                return false;
            }

            overlay = window;
            cache.Clear();
            lock (sync)
            {
                requestId = 0;
                translatingText = "";
                shownSource = "";
                shownTranslation = "";
            }
            pendingText = "";
            emptyReads = 0;
            translateFailures = 0;

            cts = new CancellationTokenSource();
            IsRunning = true;

            CancellationToken token = cts.Token;
            _ = Task.Run(() => RunAsync(token, window));
            return true;
        }

        /// <summary>Must be called on the UI thread.</summary>
        public void Stop()
        {
            if (!IsRunning)
                return;

            IsRunning = false;
            cts?.Cancel();

            SubtitleOverlay window = overlay;
            overlay = null;
            try { window?.Close(); } catch { }
        }

        public void Dispose() => Stop();

        // ------------------------------------------------------------------
        // The reading loop
        // ------------------------------------------------------------------

        private async Task RunAsync(CancellationToken ct, SubtitleOverlay ov)
        {
            int readFailures = 0;
            bool[] lastSignature = null;
            DateTime lastRead = DateTime.MinValue;

            while (!ct.IsCancellationRequested)
            {
                DateTime started = DateTime.UtcNow;
                Rectangle area = AppSettings.GetSubtitleArea();
                string tessLang = (AppLanguages.Find(AppSettings.SubtitleSourceLang) ?? AppLanguages.All[0]).Tess;

                try
                {
                    using (Bitmap bitmap = CaptureArea(area))
                    {
                        // If the translation may appear in captures, paint it out so the OCR can't read it.
                        if (ov.TryGetCaptureMask(out WpfRect shown))
                            BlankOut(bitmap, area, shown);

                        bool[] signature = ComputeSignature(bitmap, out int brightCount);
                        bool changed = lastSignature == null
                                       || SignatureDifference(signature, lastSignature) >= 3
                                       || (started - lastRead).TotalMilliseconds > ForceRefreshMs;
                        lastSignature = signature;

                        if (changed)
                        {
                            lastRead = started;

                            SubtitleOcrResult ocr = brightCount == 0
                                ? new SubtitleOcrResult()   // nothing bright in the area: no need to run OCR
                                : await service.ReadSubtitleAsync(bitmap, tessLang).ConfigureAwait(false);

                            readFailures = 0;
                            if (ct.IsCancellationRequested) break;

                            HandleRead(ocr, area, ct, ov);
                        }
                    }
                }
                catch (FileNotFoundException ex) when (ex.FileName != null && ex.FileName.EndsWith(".traineddata", StringComparison.OrdinalIgnoreCase))
                {
                    StopWithError(Loc.T("err.nodata", Path.GetFileNameWithoutExtension(ex.FileName)));
                    return;
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    AppLog.Write("Subtitle loop error: " + ex);
                    if (++readFailures >= 3)
                    {
                        StopWithError(Loc.T("err.ocr", ex.GetType().Name));
                        return;
                    }
                }

                int wait = IntervalMs - (int)(DateTime.UtcNow - started).TotalMilliseconds;
                try
                {
                    await Task.Delay(Math.Max(40, wait), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        /// <summary>Decides what a fresh read means: same subtitle, new subtitle, or no subtitle.</summary>
        private void HandleRead(SubtitleOcrResult ocr, Rectangle area, CancellationToken ct, SubtitleOverlay ov)
        {
            string text = Normalize(ocr.Text);

            if (text.Length == 0 || !ocr.HasBounds)
            {
                pendingText = "";

                // Two empty looks in a row: the subtitle is really gone (one miss can be a flicker).
                if (++emptyReads >= 2)
                {
                    bool hadSomething;
                    lock (sync)
                    {
                        hadSomething = shownSource.Length > 0 || translatingText.Length > 0;
                        requestId++;               // any translation still on its way is now obsolete
                        shownSource = "";
                        shownTranslation = "";
                        translatingText = "";
                    }

                    if (hadSomething)
                        OnUi(ct, ov.HideOverlay);
                }
                return;
            }

            emptyReads = 0;

            WpfRect original = ToDips(area, ocr);
            WpfRect monitor = ToDips(System.Windows.Forms.Screen.FromRectangle(area).Bounds);

            string showNow = null;
            bool startTranslation = false;
            int id = 0;

            lock (sync)
            {
                latestOriginal = original;
                latestMonitor = monitor;

                if (shownSource.Length > 0 && Similarity(text, shownSource) >= 0.85)
                {
                    showNow = shownTranslation;   // same subtitle (OCR wobble only): keep it, follow the position
                    pendingText = "";
                }
                else if (translatingText.Length > 0 && Similarity(text, translatingText) >= 0.85)
                {
                    pendingText = "";             // this one is already being translated
                }
                else
                {
                    bool trustworthy = ocr.Confidence >= SureConfidence
                                       || (pendingText.Length > 0 && Similarity(text, pendingText) >= 0.85);

                    if (trustworthy)
                    {
                        id = ++requestId;
                        translatingText = text;
                        shownSource = "";
                        shownTranslation = "";
                        pendingText = "";
                        startTranslation = true;
                    }
                    else
                    {
                        pendingText = text;       // wait for a second matching read before trusting it
                    }
                }
            }

            if (showNow != null)
            {
                OnUi(ct, () => ov.Present(showNow, original, monitor, AppSettings.SubtitleMode, AppSettings.SubtitleFontSize));
            }
            else if (startTranslation)
            {
                if (cache.TryGetValue(CacheKey(text), out string cached))
                {
                    // Seen before: no network needed.
                    lock (sync)
                    {
                        shownSource = text;
                        shownTranslation = cached;
                        translatingText = "";
                    }

                    OnUi(ct, () => ov.Present(cached, original, monitor, AppSettings.SubtitleMode, AppSettings.SubtitleFontSize));
                }
                else
                {
                    // The old translation belongs to the previous subtitle; don't leave it hanging over the new one.
                    OnUi(ct, ov.HideOverlay);
                    _ = TranslateAndShowAsync(text, id, ct, ov);
                }
            }
        }

        /// <summary>Runs beside the reading loop, so the next look at the screen never waits for the network.</summary>
        private async Task TranslateAndShowAsync(string text, int id, CancellationToken ct, SubtitleOverlay ov)
        {
            string translation;
            try
            {
                translation = await TranslateAsync(text).ConfigureAwait(false);
                Interlocked.Exchange(ref translateFailures, 0);
            }
            catch (Exception ex)
            {
                AppLog.Write("Subtitle translation failed: " + ex.Message);

                lock (sync)
                {
                    if (requestId == id)
                        translatingText = ""; // lets the next read try again
                }

                if (Interlocked.Increment(ref translateFailures) >= 3)
                    StopWithError(Loc.T("err.network"));
                return;
            }

            WpfRect original, monitor;
            lock (sync)
            {
                if (id != requestId || ct.IsCancellationRequested)
                    return;                   // a newer subtitle took over while this one was on its way

                shownSource = text;
                shownTranslation = translation;
                translatingText = "";
                original = latestOriginal;    // the subtitle may have moved while we waited
                monitor = latestMonitor;
            }

            OnUi(ct, () => ov.Present(translation, original, monitor, AppSettings.SubtitleMode, AppSettings.SubtitleFontSize));
        }

        private static string CacheKey(string text) =>
            AppSettings.SubtitleSourceLang + ">" + AppSettings.SubtitleTargetLang + "|" + text;

        private async Task<string> TranslateAsync(string text)
        {
            var result = await service.TranslateTextAsync(
                text, AppSettings.SubtitleTargetLang, AppSettings.SubtitleSourceLang, AppSettings.SelectedApi).ConfigureAwait(false);

            if (cache.Count >= MaxCache)
                cache.Clear();

            cache[CacheKey(text)] = result.Text;
            return result.Text;
        }

        private void OnUi(CancellationToken ct, Action action)
        {
            if (ct.IsCancellationRequested)
                return;

            try
            {
                dispatcher.Invoke(() =>
                {
                    if (!ct.IsCancellationRequested)
                        action();
                });
            }
            catch (Exception ex)
            {
                AppLog.Write("Subtitle overlay error: " + ex.Message);
            }
        }

        private void StopWithError(string message)
        {
            dispatcher.BeginInvoke(new Action(() =>
            {
                Stop();
                Stopped?.Invoke(message);
            }));
        }

        // ------------------------------------------------------------------
        // Screen capture and change detection
        // ------------------------------------------------------------------

        private static void BlankOut(Bitmap bitmap, Rectangle area, WpfRect shown)
        {
            double scale = NativeMethods.SystemDpiScale();
            var box = new Rectangle(
                (int)Math.Floor(shown.Left * scale) - area.Left - 2,
                (int)Math.Floor(shown.Top * scale) - area.Top - 2,
                (int)Math.Ceiling(shown.Width * scale) + 4,
                (int)Math.Ceiling(shown.Height * scale) + 4);

            box.Intersect(new Rectangle(0, 0, bitmap.Width, bitmap.Height));
            if (box.Width <= 0 || box.Height <= 0)
                return;

            using (Graphics g = Graphics.FromImage(bitmap))
                g.FillRectangle(System.Drawing.Brushes.Black, box);
        }

        private static Bitmap CaptureArea(Rectangle area)
        {
            var bitmap = new Bitmap(area.Width, area.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(bitmap))
                g.CopyFromScreen(area.Left, area.Top, 0, 0, area.Size);
            return bitmap;
        }

        /// <summary>A coarse "which spots are bright" picture of the area, cheap enough to compare every time.</summary>
        private static bool[] ComputeSignature(Bitmap bitmap, out int brightCount)
        {
            var signature = new bool[SignatureCols * SignatureRows];
            brightCount = 0;

            var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            try
            {
                int stride = data.Stride;
                var raw = new byte[Math.Abs(stride) * bitmap.Height];
                Marshal.Copy(data.Scan0, raw, 0, raw.Length);

                for (int row = 0; row < SignatureRows; row++)
                {
                    int y = Math.Min(bitmap.Height - 1, (int)((row + 0.5) * bitmap.Height / SignatureRows));
                    for (int col = 0; col < SignatureCols; col++)
                    {
                        int x = Math.Min(bitmap.Width - 1, (int)((col + 0.5) * bitmap.Width / SignatureCols));
                        int i = y * stride + x * 3; // B, G, R
                        int luminance = (29 * raw[i] + 150 * raw[i + 1] + 77 * raw[i + 2]) >> 8;

                        if (luminance >= BrightThreshold)
                        {
                            signature[row * SignatureCols + col] = true;
                            brightCount++;
                        }
                    }
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            return signature;
        }

        private static int SignatureDifference(bool[] a, bool[] b)
        {
            int difference = 0;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) difference++;
            return difference;
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private static WpfRect ToDips(Rectangle pixels)
        {
            double scale = NativeMethods.SystemDpiScale();
            return new WpfRect(pixels.Left / scale, pixels.Top / scale, pixels.Width / scale, pixels.Height / scale);
        }

        private static WpfRect ToDips(Rectangle area, SubtitleOcrResult ocr)
        {
            double scale = NativeMethods.SystemDpiScale();
            return new WpfRect((area.Left + ocr.X) / scale, (area.Top + ocr.Y) / scale, ocr.Width / scale, ocr.Height / scale);
        }

        private static string Normalize(string text) =>
            string.IsNullOrWhiteSpace(text) ? "" : Regex.Replace(text, @"\s+", " ").Trim();

        /// <summary>1.0 = identical, 0.0 = nothing in common. Used to ignore one-letter OCR wobble.</summary>
        private static double Similarity(string a, string b)
        {
            a = a.ToLowerInvariant();
            b = b.ToLowerInvariant();

            int longest = Math.Max(a.Length, b.Length);
            if (longest == 0)
                return 1.0;

            return 1.0 - LevenshteinDistance(a, b) / (double)longest;
        }

        private static int LevenshteinDistance(string a, string b)
        {
            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];

            for (int j = 0; j <= b.Length; j++)
                previous[j] = j;

            for (int i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                }

                int[] swap = previous;
                previous = current;
                current = swap;
            }

            return previous[b.Length];
        }
    }
}
