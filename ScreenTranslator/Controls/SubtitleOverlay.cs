#nullable disable
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Size = System.Windows.Size;

namespace ScreenTranslator
{
    /// <summary>
    /// The translated subtitle. It is click-through (the video underneath keeps working) and excluded from screen
    /// capture, so the OCR never reads the translation it just drew.
    /// </summary>
    public sealed class SubtitleOverlay : Window
    {
        private const double Gap = 8;

        private static readonly SolidColorBrush AboveBackground = Frozen(Color.FromArgb(0xD9, 0x10, 0x13, 0x18));
        private static readonly SolidColorBrush CoverBackground = Frozen(Color.FromArgb(0xF8, 0x10, 0x13, 0x18));

        private readonly Border card;
        private readonly TextBlock text;

        private string lastText;
        private string lastMode;
        private double lastFontSize;
        private Rect lastOriginal;

        private IntPtr handle;
        private bool excludedFromCapture = true;
        private readonly object maskLock = new object();
        private Rect maskBounds;
        private bool maskActive;

        private readonly DispatcherTimer hideTimer = new DispatcherTimer();
        private bool hasAnchor;
        private string anchorMode;
        private double anchorTop, anchorBottom, anchorCenter;

        public SubtitleOverlay()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = System.Windows.Media.Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.WidthAndHeight;
            IsHitTestVisible = false;
            UseLayoutRounding = true;

            text = new TextBlock
            {
                Foreground = Frozen(Color.FromRgb(0xFF, 0xFF, 0xFF)),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                FontWeight = FontWeights.Medium
            };

            card = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(16, 8, 16, 10),
                Child = text
            };

            Content = card;

            hideTimer.Tick += (s, e) => HideOverlay();
            Closed += (s, e) => hideTimer.Stop();
        }

        /// <summary>
        /// Makes the window click-through and invisible to screen capture. Returns false when Windows can't hide it
        /// from capture (before Windows 10 version 2004); subtitle translation can't work then.
        /// </summary>
        public bool Prepare()
        {
            handle = new WindowInteropHelper(this).EnsureHandle();
            IntPtr hwnd = handle;

            int style = NativeMethods.GetWindowLong(hwnd, NativeMethods.GwlExStyle);
            NativeMethods.SetWindowLong(hwnd, NativeMethods.GwlExStyle,
                style | NativeMethods.WsExTransparent | NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow);

            bool supported = NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WdaExcludeFromCapture);
            excludedFromCapture = supported;
            return supported;
        }

        /// <summary>
        /// Hidden from screenshots and recordings unless the user asked for them. "Cover" mode always stays hidden:
        /// it sits on top of the original, and the reader needs to see the original beneath it.
        /// </summary>
        private void SetCaptureVisibility(bool visible)
        {
            bool shouldExclude = !visible;
            if (shouldExclude == excludedFromCapture || handle == IntPtr.Zero)
                return;

            uint affinity = shouldExclude ? NativeMethods.WdaExcludeFromCapture : NativeMethods.WdaNone;
            if (NativeMethods.SetWindowDisplayAffinity(handle, affinity))
                excludedFromCapture = shouldExclude;
        }

        /// <summary>
        /// When the translation is visible in captures, tells the reader which area it covers, so that area can be
        /// treated as empty and the app never reads its own translation.
        /// </summary>
        public bool TryGetCaptureMask(out Rect bounds)
        {
            lock (maskLock)
            {
                bounds = maskBounds;
                return maskActive && !excludedFromCapture;
            }
        }

        /// <summary>
        /// Shows the translation. <paramref name="original"/> is where the original subtitle sits, <paramref name="area"/>
        /// the subtitle area the user chose and <paramref name="monitor"/> the screen it is on, all in WPF units.
        /// The box is anchored at the original's edge and grows upward, so a subtitle that turns from one line into
        /// two never overlaps its translation.
        /// </summary>
        public void Present(string translation, Rect original, Rect area, Rect monitor, string mode, double fontSize)
        {
            bool cover = mode == "cover";

            hideTimer.Stop(); // a translation is here: no pending hide
            SetCaptureVisibility(AppSettings.SubtitleInCaptures && !cover);

            // The same translation stays exactly where it is. Above the original, its place no longer depends on the
            // OCR box at all; only "cover" follows the size of the original, ignoring pixel jitter.
            if (IsVisible && translation == lastText && mode == lastMode && Math.Abs(fontSize - lastFontSize) < 0.1
                && (!cover || IsNear(original, lastOriginal, 4)))
                return;

            lastText = translation;
            lastMode = mode;
            lastFontSize = fontSize;
            lastOriginal = original;

            // A steady place. The OCR box changes with every subtitle (one line or two, a long or a short sentence),
            // and following it made the translation jump around. Subtitles are centred in the video, so the box is
            // always centred on the subtitle area; vertically the anchor only ever moves up (above) or down (cover),
            // because subtitles grow upward from a fixed bottom line.
            if (!hasAnchor || mode != anchorMode)
            {
                anchorTop = original.Top;
                anchorBottom = original.Bottom;
                anchorMode = mode;
                hasAnchor = true;
            }
            else
            {
                anchorTop = Math.Min(anchorTop, original.Top);
                anchorBottom = Math.Max(anchorBottom, original.Bottom);
            }
            // If the subtitle clearly is not in the middle of the area (an area drawn off-centre, a side caption),
            // follow the subtitle itself instead, so the translation still sits over it.
            double areaCenter = area.Left + area.Width / 2;
            double originalCenter = original.Left + original.Width / 2;
            anchorCenter = Math.Abs(originalCenter - areaCenter) <= Math.Max(80, area.Width * 0.15)
                ? areaCenter
                : originalCenter;

            text.Text = translation;
            text.FontSize = fontSize;

            // Wrap at a steady width (about the subtitle area's), so long translations become two lines in the same
            // place instead of one line that runs off to the sides.
            double maxWidth = Math.Max(320, Math.Min(monitor.Width * 0.8, Math.Max(area.Width, 480)));
            card.Background = cover ? CoverBackground : AboveBackground;
            card.MaxWidth = maxWidth;
            card.MinWidth = cover ? Math.Min(maxWidth, original.Width + 32) : 0;
            card.MinHeight = cover ? original.Height + 12 : 0;

            card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size size = card.DesiredSize;

            double left = anchorCenter - size.Width / 2;
            double bottom = cover ? anchorBottom + 8 : anchorTop - Gap;
            double top = bottom - size.Height;

            if (left + size.Width > monitor.Right) left = monitor.Right - size.Width;
            if (left < monitor.Left) left = monitor.Left;
            if (top + size.Height > monitor.Bottom) top = monitor.Bottom - size.Height;
            if (top < monitor.Top) top = monitor.Top;

            Left = left;
            Top = top;

            lock (maskLock)
            {
                maskBounds = new Rect(left, top, size.Width, size.Height);
                maskActive = true;
            }

            if (!IsVisible)
            {
                Opacity = 0;
                Show();
                BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
            }
        }

        /// <summary>
        /// Hides the translation unless a new one arrives first. Used when the subtitle changed: the old translation
        /// stays for a moment instead of blinking off and on while the new one is on its way.
        /// </summary>
        public void HideAfter(int milliseconds)
        {
            if (!IsVisible || hideTimer.IsEnabled)
                return;

            hideTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
            hideTimer.Start();
        }

        public void HideOverlay()
        {
            hideTimer.Stop();
            lastText = null;

            lock (maskLock)
                maskActive = false;

            if (IsVisible)
                Hide();
        }

        private static bool IsNear(Rect a, Rect b, double tolerance) =>
            Math.Abs(a.Left - b.Left) <= tolerance && Math.Abs(a.Top - b.Top) <= tolerance
            && Math.Abs(a.Width - b.Width) <= tolerance && Math.Abs(a.Height - b.Height) <= tolerance;

        private static SolidColorBrush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }
}
