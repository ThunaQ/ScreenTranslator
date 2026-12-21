#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RectangleF = System.Drawing.RectangleF;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using Size = System.Windows.Size;

namespace ScreenTranslator
{
    /// <summary>
    /// The screen translation drawn where the original text was: the selected part of the screen, with every piece
    /// of text covered by its translation in a matching background and text colour and a size that fits the place.
    /// Hold the left mouse button (or use the toolbar) to peek at the original. Esc, right click or clicking
    /// somewhere else closes it.
    /// </summary>
    public sealed class LayoutOverlay : Window
    {
        private const double BarHeight = 34;
        private const double BarGap = 6;
        private const double BarWidth = 250; // room the toolbar needs beside a narrow selection
        private const double MinFontSize = 7;
        private const double MaxFontSize = 72;

        private static readonly FontFamily TextFont = new FontFamily("Segoe UI Variable Text, Segoe UI");
        private static readonly FontFamily GlyphFont = new FontFamily("Segoe MDL2 Assets");

        private readonly Canvas layer;
        private readonly TextBlock toggleGlyph;
        private readonly TextBlock toggleText;
        private readonly TextBlock copyGlyph;
        private readonly DispatcherTimer copiedTimer;
        private readonly string fullTranslation;

        private bool pinnedOriginal;   // toolbar toggle
        private bool peeking;          // mouse held down on the picture
        private bool wasActivated;

        /// <param name="snapshot">The selected part of the screen as it was captured.</param>
        /// <param name="pictureWidth">Width of the captured picture in pixels (the blocks are in these pixels).</param>
        /// <param name="anchor">The selection in screen DIPs.</param>
        public LayoutOverlay(BitmapSource snapshot, int pictureWidth, int pictureHeight,
                             IReadOnlyList<LayoutBlock> blocks, string fullTranslation, Rect anchor)
        {
            this.fullTranslation = fullTranslation ?? "";

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = System.Windows.Media.Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ResizeMode = ResizeMode.NoResize;
            UseLayoutRounding = true;
            Title = "ScreenTranslator";

            // --- the picture with the translations on top ---
            var picture = new Grid { Width = anchor.Width, Height = anchor.Height, ClipToBounds = true };
            picture.Children.Add(new Image { Source = snapshot, Stretch = Stretch.Fill });

            layer = new Canvas { Width = anchor.Width, Height = anchor.Height };
            double kx = anchor.Width / Math.Max(1, pictureWidth);
            double ky = anchor.Height / Math.Max(1, pictureHeight);
            foreach (FrameworkElement element in BuildBlocks(blocks, kx, ky, anchor.Width, anchor.Height))
            {
                layer.Children.Add(element);
            }
            picture.Children.Add(layer);

            picture.Cursor = Cursors.Hand;
            picture.ToolTip = Loc.T("layout.original");
            picture.MouseLeftButtonDown += (s, e) => { peeking = true; UpdateLayer(); picture.CaptureMouse(); };
            picture.MouseLeftButtonUp += (s, e) => { peeking = false; UpdateLayer(); picture.ReleaseMouseCapture(); };
            picture.LostMouseCapture += (s, e) => { if (peeking) { peeking = false; UpdateLayer(); } };

            // --- the toolbar ---
            Border toggleButton = CreateButton("\uE7B3", Loc.T("layout.original"), ToggleOriginal, out toggleGlyph, out toggleText);
            Border copyButton = CreateButton("\uE8C8", null, OnCopy, out copyGlyph, out _);
            copyButton.ToolTip = Loc.T("popup.copy");
            Border closeButton = CreateButton("\uE711", null, Close, out _, out _);
            closeButton.ToolTip = Loc.T("popup.close");

            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(toggleButton);
            buttons.Children.Add(copyButton);
            buttons.Children.Add(closeButton);

            var bar = new Border
            {
                Height = BarHeight,
                Padding = new Thickness(3),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Background = Frozen(Color.FromArgb(0xF2, 0x1B, 0x1F, 0x26)),
                BorderBrush = Frozen(Color.FromRgb(0x2E, 0x34, 0x3E)),
                Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 1, Opacity = 0.4, Color = Colors.Black },
                Child = buttons
            };

            // --- placement: toolbar under the selection, above it when there is no room, inside as a last resort ---
            double screenTop = SystemParameters.VirtualScreenTop;
            double screenBottom = screenTop + SystemParameters.VirtualScreenHeight;
            double screenRight = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth;
            double extra = BarHeight + BarGap;

            bool below = anchor.Bottom + extra <= screenBottom;
            bool above = !below && anchor.Top - extra >= screenTop;
            bool inside = !below && !above;

            double width = inside ? anchor.Width : Math.Max(anchor.Width, Math.Min(BarWidth, screenRight - anchor.Left));
            double height = inside ? anchor.Height : anchor.Height + extra;

            var root = new Grid { Width = width, Height = height };
            picture.HorizontalAlignment = HorizontalAlignment.Left;
            picture.VerticalAlignment = above ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            root.Children.Add(picture);

            bar.HorizontalAlignment = anchor.Width >= BarWidth || inside ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            bar.VerticalAlignment = above ? VerticalAlignment.Top : VerticalAlignment.Bottom;
            if (inside)
                bar.Margin = new Thickness(8);
            root.Children.Add(bar);

            Content = root;
            Left = anchor.Left;
            Top = above ? anchor.Top - extra : anchor.Top;
            Width = width;
            Height = height;

            copiedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.4) };
            copiedTimer.Tick += (s, e) =>
            {
                copiedTimer.Stop();
                copyGlyph.Text = "\uE8C8";
            };

            KeyDown += OnKeyDown;
            MouseRightButtonUp += (s, e) => Close();
            Activated += (s, e) => wasActivated = true;
            Deactivated += (s, e) =>
            {
                // Clicking anywhere else puts it away, like a menu.
                if (wasActivated && IsLoaded)
                    Dispatcher.BeginInvoke(new Action(() => { try { Close(); } catch (InvalidOperationException) { } }));
            };
            Closed += (s, e) => copiedTimer.Stop();
            Opacity = 0;
            Loaded += (s, e) =>
            {
                BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, TimeSpan.FromMilliseconds(160)));
                Activate();
                Focus();
            };
        }

        // ------------------------------------------------------------------
        // One translated block
        // ------------------------------------------------------------------

        /// <summary>
        /// Places every translation over its original:
        ///  - the original font size is worked out from the original letters, and text that was the same size keeps
        ///    one size here, so the page keeps one look;
        ///  - a translation longer than the original takes free room inside its own background (button, bar, panel) -
        ///    to the right for a single line, below for a paragraph - and only shrinks when that room runs out,
        ///    never below 60% of the original size;
        ///  - a button label is centred in its button.
        /// </summary>
        private static List<FrameworkElement> BuildBlocks(IReadOnlyList<LayoutBlock> blocks, double kx, double ky, double areaWidth, double areaHeight)
        {
            var items = new List<(LayoutBlock Block, Rect Box, double Size, double Pad)>();
            foreach (LayoutBlock block in blocks)
            {
                if (string.IsNullOrWhiteSpace(block.Translation))
                    continue;

                double size = Math.Min(MaxFontSize, Math.Max(MinFontSize, EstimateFontSize(block, ky)));
                double pad = Math.Max(2, Math.Round(size * 0.15));
                var box = new Rect(block.Bounds.X * kx - pad, block.Bounds.Y * ky - pad,
                                   block.Bounds.Width * kx + pad * 2, block.Bounds.Height * ky + pad * 2);
                items.Add((block, box, size, pad));
            }

            // One size per group of similar sizes: body text, labels and titles each stay uniform.
            var order = Enumerable.Range(0, items.Count).OrderBy(i => items[i].Size).ToList();
            for (int start = 0; start < order.Count;)
            {
                int end = start;
                while (end + 1 < order.Count && items[order[end + 1]].Size <= items[order[start]].Size * 1.15)
                    end++;

                double shared = items[order[(start + end) / 2]].Size;
                for (int k = start; k <= end; k++)
                {
                    var item = items[order[k]];
                    items[order[k]] = (item.Block, item.Box, shared, item.Pad);
                }
                start = end + 1;
            }

            var placed = items.Select(i => i.Box).ToList();
            var result = new List<FrameworkElement>();

            foreach (int index in Enumerable.Range(0, items.Count).OrderBy(i => items[i].Box.Top).ThenBy(i => items[i].Box.Left))
            {
                var (block, box, size, pad) = items[index];
                TextBlock text = CreateText(block);

                // The plain background around the text, in DIPs.
                RectangleF b = block.Bounds;
                double containerLeft = block.RoomLeft >= LayoutBlock.Unbounded ? 0 : (b.Left - block.RoomLeft) * kx;
                double containerRight = block.RoomRight >= LayoutBlock.Unbounded ? areaWidth : (b.Right + block.RoomRight) * kx;
                double containerTop = block.RoomAbove >= LayoutBlock.Unbounded ? 0 : (b.Top - block.RoomAbove) * ky;
                double containerBottom = block.RoomBelow >= LayoutBlock.Unbounded ? areaHeight : (b.Bottom + block.RoomBelow) * ky;

                // Never over another translation either.
                double rightLimit = Math.Min(areaWidth, Math.Max(box.Right, containerRight));
                for (int j = 0; j < placed.Count; j++)
                {
                    if (j == index) continue;
                    Rect other = placed[j];
                    if (other.Top < box.Bottom && other.Bottom > box.Top && other.Left >= box.Right - 1)
                        rightLimit = Math.Min(rightLimit, Math.Max(box.Right, other.Left - 2));
                }

                bool paragraph = block.LineCount > 1;

                // A button: a single line with its background ending close on every side.
                bool button = !paragraph
                              && block.RoomLeft < LayoutBlock.Unbounded && block.RoomRight < LayoutBlock.Unbounded
                              && block.RoomAbove < LayoutBlock.Unbounded && block.RoomBelow < LayoutBlock.Unbounded
                              && block.RoomLeft * kx < size * 5 && block.RoomRight * kx < size * 5
                              && (block.RoomAbove + block.RoomBelow) * ky < size * 3;

                double left = box.Left;
                double width = box.Width;
                if (button)
                {
                    left = Math.Min(box.Left, containerLeft + 2);
                    width = Math.Max(box.Right, rightLimit - 2) - left;
                    text.TextAlignment = TextAlignment.Center;
                }

                double maxWidth = Math.Max(width, rightLimit - left);
                double textHeight = Measure(text, size, width - pad);
                bool fits = textHeight <= box.Height - pad + size * 0.4;

                if (!fits && !paragraph && !button)
                {
                    // A single line (label, title): prefer staying on one line, wider.
                    double oneLine = MeasureWidth(text, size) + pad * 2;
                    if (oneLine <= maxWidth)
                    {
                        width = Math.Max(width, oneLine);
                        textHeight = Measure(text, size, width - pad);
                        fits = true;
                    }
                }

                // Room below: inside the same background, above the next translation.
                double bottomLimit = Math.Min(areaHeight, Math.Max(box.Bottom, containerBottom));
                for (int j = 0; j < placed.Count; j++)
                {
                    if (j == index) continue;
                    Rect other = placed[j];
                    if (other.Left < left + width && other.Right > left && other.Top >= box.Bottom - 1)
                        bottomLimit = Math.Min(bottomLimit, Math.Max(box.Bottom, other.Top - 2));
                }
                double topLimit = Math.Max(0, Math.Min(box.Top, containerTop));
                double maxHeight = bottomLimit - box.Top;

                if (!fits)
                {
                    fits = textHeight <= maxHeight - pad;
                    if (!fits && !button && width < maxWidth)
                    {
                        width = maxWidth; // use the free room to the right as well
                        textHeight = Measure(text, size, width - pad);
                        fits = textHeight <= maxHeight - pad;
                    }
                }

                double floor = Math.Max(MinFontSize, size * 0.6);
                double target = button ? box.Height - pad + size * 0.4 : maxHeight - pad;
                while (!fits && size > floor)
                {
                    size = Math.Max(floor, size * 0.93);
                    textHeight = Measure(text, size, width - pad);
                    target = button ? box.Height - pad + size * 0.4 : maxHeight - pad;
                    fits = textHeight <= target;
                }

                // Height: the original's or what the text needs, kept inside its background where possible. A small
                // difference is split above and below so the text stays centred on the original line.
                double height = Math.Max(box.Height, textHeight + pad);
                double top = box.Top;
                double extra = height - box.Height;
                if (extra > 0 && (extra <= size * 0.6 || button))
                    top -= extra / 2;
                if (top + height > bottomLimit) top = bottomLimit - height;
                if (top < topLimit) top = topLimit;

                var final = new Rect(left, top, width, height);
                placed[index] = final;

                var border = new Border
                {
                    Background = Frozen(ToWpf(block.Background)),
                    CornerRadius = new CornerRadius(button ? 0 : Math.Min(4, pad)),
                    Padding = new Thickness(pad / 2),
                    Width = final.Width,
                    Height = final.Height,
                    Child = text,
                    ToolTip = block.Text
                };
                Canvas.SetLeft(border, final.Left);
                Canvas.SetTop(border, final.Top);
                result.Add(border);
            }

            return result;
        }

        /// <summary>
        /// The original font size in DIPs: each original line's letter height divided by how tall the same words are
        /// when drawn here at a known size. Works whatever letters the line has (capitals, descenders, digits).
        /// </summary>
        private static double EstimateFontSize(LayoutBlock block, double ky)
        {
            var typeface = new Typeface(TextFont, FontStyles.Normal, block.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
            var sizes = new List<double>();

            foreach (var (line, height) in block.Lines)
            {
                if (height <= 0 || string.IsNullOrWhiteSpace(line))
                    continue;

                var formatted = new FormattedText(line, System.Globalization.CultureInfo.InvariantCulture,
                    System.Windows.FlowDirection.LeftToRight, typeface, 100, System.Windows.Media.Brushes.Black, 1.0);
                Rect ink = formatted.BuildGeometry(new System.Windows.Point()).Bounds;
                if (ink.IsEmpty || ink.Height < 10)
                    continue;

                sizes.Add(height * ky / (ink.Height / 100));
            }

            if (sizes.Count == 0)
                return block.LineHeight * ky / 0.8;

            sizes.Sort();
            return sizes[sizes.Count / 2];
        }

        private static TextBlock CreateText(LayoutBlock block)
        {
            var text = new TextBlock
            {
                Text = block.Translation,
                Foreground = Frozen(ToWpf(block.Foreground)),
                FontFamily = TextFont,
                FontWeight = block.Bold ? FontWeights.Bold : FontWeights.Normal,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Left,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight
            };
            TextOptions.SetTextFormattingMode(text, TextFormattingMode.Display);
            return text;
        }

        /// <summary>Height the text needs at this size when wrapped to this width.</summary>
        private static double Measure(TextBlock text, double size, double width)
        {
            text.FontSize = size;
            text.LineHeight = size * 1.2;
            text.Measure(new Size(Math.Max(4, width), double.PositiveInfinity));
            return text.DesiredSize.Height;
        }

        /// <summary>Width the text needs on a single line at this size.</summary>
        private static double MeasureWidth(TextBlock text, double size)
        {
            text.FontSize = size;
            text.LineHeight = size * 1.2;
            text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return text.DesiredSize.Width;
        }

        // ------------------------------------------------------------------
        // Toolbar
        // ------------------------------------------------------------------

        private void ToggleOriginal()
        {
            pinnedOriginal = !pinnedOriginal;
            toggleText.Text = Loc.T(pinnedOriginal ? "layout.translated" : "layout.original");
            toggleGlyph.Text = pinnedOriginal ? "\uE8C1" : "\uE7B3"; // translate / eye
            UpdateLayer();
        }

        private void UpdateLayer()
        {
            layer.Visibility = pinnedOriginal || peeking ? Visibility.Hidden : Visibility.Visible;
        }

        private void OnCopy()
        {
            try
            {
                System.Windows.Clipboard.SetText(fullTranslation);
            }
            catch
            {
                return; // clipboard briefly locked by another app
            }

            copyGlyph.Text = "\uE73E"; // check mark
            copiedTimer.Stop();
            copiedTimer.Start();
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Close();
            }
            else if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                OnCopy();
            }
            else if (e.Key == Key.Space)
            {
                ToggleOriginal();
            }
        }

        private static Border CreateButton(string glyph, string label, Action onClick, out TextBlock glyphBlock, out TextBlock labelBlock)
        {
            var normal = Frozen(Color.FromRgb(0xB4, 0xBC, 0xC8));
            var hot = Frozen(Color.FromRgb(0xF0, 0xF2, 0xF5));

            var icon = new TextBlock
            {
                Text = glyph,
                FontFamily = GlyphFont,
                FontSize = 12,
                Foreground = normal,
                VerticalAlignment = VerticalAlignment.Center
            };

            var caption = new TextBlock
            {
                Text = label ?? "",
                FontFamily = TextFont,
                FontSize = 12.5,
                Foreground = normal,
                Margin = new Thickness(7, 0, 2, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = label == null ? Visibility.Collapsed : Visibility.Visible
            };

            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            content.Children.Add(icon);
            content.Children.Add(caption);

            var button = new Border
            {
                MinWidth = 26,
                Padding = new Thickness(label == null ? 0 : 8, 0, label == null ? 0 : 8, 0),
                CornerRadius = new CornerRadius(6),
                Background = System.Windows.Media.Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = content
            };

            button.MouseEnter += (s, e) =>
            {
                button.Background = Frozen(Color.FromRgb(0x2B, 0x31, 0x3B));
                icon.Foreground = hot;
                caption.Foreground = hot;
            };
            button.MouseLeave += (s, e) =>
            {
                button.Background = System.Windows.Media.Brushes.Transparent;
                icon.Foreground = normal;
                caption.Foreground = normal;
            };
            button.MouseLeftButtonDown += (s, e) => e.Handled = true;
            button.MouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                onClick();
            };

            glyphBlock = icon;
            labelBlock = caption;
            return button;
        }

        private static Color ToWpf(System.Drawing.Color c) => Color.FromRgb(c.R, c.G, c.B);

        private static SolidColorBrush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }
}
