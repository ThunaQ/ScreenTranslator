#nullable disable
using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;

namespace ScreenTranslator
{
    /// <summary>
    /// A frame the user drags over the place where subtitles appear and resizes by pulling its edges. Only the
    /// text inside the frame is read and translated. "Save area" stores it in screen pixels.
    /// </summary>
    public partial class SubtitleAreaEditor : Window
    {
        private readonly double scale = NativeMethods.SystemDpiScale(); // screen pixels per WPF unit

        public SubtitleAreaEditor()
        {
            InitializeComponent();

            // Start where the area is now (or at the default spot near the bottom of the screen).
            System.Drawing.Rectangle area = AppSettings.GetSubtitleArea();
            Left = area.Left / scale;
            Top = area.Top / scale;
            Width = area.Width / scale;
            Height = area.Height / scale;

            SourceInitialized += (s, e) =>
            {
                // If subtitle translation is running, keep this frame out of what the OCR sees.
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WdaExcludeFromCapture);
            };

            Loaded += (s, e) =>
            {
                Activate();
                UpdateSizeText();
            };

            SizeChanged += (s, e) => UpdateSizeText();
        }

        private void UpdateSizeText()
        {
            TxtSize.Text = (int)Math.Round(ActualWidth * scale) + " × " + (int)Math.Round(ActualHeight * scale) + " px";
        }

        private void Frame_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // the button was released before the drag started
            }
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            AppSettings.SubtitleAreaX = (int)Math.Round(Left * scale);
            AppSettings.SubtitleAreaY = (int)Math.Round(Top * scale);
            AppSettings.SubtitleAreaWidth = (int)Math.Round(ActualWidth * scale);
            AppSettings.SubtitleAreaHeight = (int)Math.Round(ActualHeight * scale);

            try
            {
                AppSettings.Save();
            }
            catch (Exception ex)
            {
                AppLog.Write("Could not save the subtitle area: " + ex.Message);
            }

            DialogResult = true;
        }
    }
}
