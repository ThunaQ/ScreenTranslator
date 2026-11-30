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
        /// Shows the translation. <paramref name="original"/> is where the original subtitle sits and
        /// <paramref name="monitor"/> the screen it is on, both in WPF units. The box is anchored at the original's
        /// edge and grows upward, so a subtitle that turns from one line into two never overlaps its translation.
        /// </summary>
        public void Present(string translation, Rect original, Rect monitor, string mode, double fontSize)
        {
            bool cover = mode == "cover";

            SetCaptureVisibility(AppSettings.SubtitleInCaptures && !cover);

            // Ignore pixel jitter so the box doesn't tremble while the same subtitle stays on screen.
            if (IsVisible && translation == lastText && mode == lastMode
                && Math.Abs(fontSize - lastFontSize) < 0.1 && IsNear(original, lastOriginal, 4))
                return;

            lastText = translation;
            lastMode = mode;
            lastFontSize = fontSize;
            lastOriginal = original;

            text.Text = translation;
            text.FontSize = fontSize;

            double maxWidth = Math.Max(320, monitor.Width * 0.8);
            card.Background = cover ? CoverBackground : AboveBackground;
            card.MaxWidth = maxWidth;
            card.MinWidth = cover ? Math.Min(maxWidth, original.Width + 32) : 0;
            card.MinHeight = cover ? original.Height + 12 : 0;

            card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size size = card.DesiredSize;

            double left = original.Left + original.Width / 2 - size.Width / 2;
            double bottom = cover ? original.Bottom + 8 : original.Top - Gap;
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
                Show();
        }

        public void HideOverlay()
        {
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
