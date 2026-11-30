#nullable disable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using ComboBox = System.Windows.Controls.ComboBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;

namespace ScreenTranslator
{
    /// <summary>An entry of the From / To lists. "auto" means "detect the language".</summary>
    public sealed class LanguageChoice
    {
        public LanguageChoice(string code)
        {
            Code = code;
        }

        public string Code { get; }

        public string Name => Code == "auto" ? Loc.T("widget.auto") : (AppLanguages.Find(Code)?.Name ?? Code);
    }

    /// <summary>
    /// A small box opened with a shortcut. Type a word and it lists the meanings like a dictionary; type a sentence
    /// and it translates it. It translates while you type, Enter translates at once, Esc or the cross hides it.
    /// </summary>
    public partial class QuickTranslateWindow : Window
    {
        private readonly TranslationService translationService;
        private readonly DictionaryService dictionaryService;
        private readonly DispatcherTimer debounce;
        private readonly DispatcherTimer copiedTimer;

        private CancellationTokenSource cts;
        private int requestId;
        private string lastDetected;
        private bool ready;

        public QuickTranslateWindow(TranslationService translationService, DictionaryService dictionaryService)
        {
            this.translationService = translationService;
            this.dictionaryService = dictionaryService;

            InitializeComponent();

            ApplySettings();
            BuildLanguageLists();
            PlaceWindow();

            debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
            debounce.Tick += (s, e) =>
            {
                debounce.Stop();
                _ = TranslateNowAsync();
            };

            copiedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.3) };
            copiedTimer.Tick += (s, e) =>
            {
                copiedTimer.Stop();
                LocBind.Set(BtnCopy, ContentControl.ContentProperty, "history.copy");
            };

            TxtInput.TextChanged += (s, e) =>
            {
                debounce.Stop();

                if (TxtInput.Text.Trim().Length == 0)
                {
                    CancelPending();
                    ClearResults();
                }
                else
                {
                    debounce.Start(); // translate shortly after the user stops typing
                }
            };

            CmbFrom.SelectionChanged += OnLanguageChanged;
            CmbTo.SelectionChanged += OnLanguageChanged;

            Loc.LanguageChanged += BuildLanguageLists;
            Closed += (s, e) =>
            {
                Loc.LanguageChanged -= BuildLanguageLists;
                CancelPending();
            };

            ready = true;
        }

        // ------------------------------------------------------------------
        // Showing and hiding
        // ------------------------------------------------------------------

        /// <summary>The shortcut: hide the box when it is in front, otherwise bring it up ready for typing.</summary>
        public void Toggle()
        {
            if (IsVisible && IsActive)
                HideWidget();
            else
                ShowWidget();
        }

        public void ShowWidget()
        {
            if (!IsVisible)
                Show();

            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;

            // Briefly topmost so it really comes to the front even when "keep on top" is off.
            Topmost = true;
            Activate();
            Topmost = AppSettings.WidgetTopmost;

            TxtInput.Focus();
            TxtInput.SelectAll();
        }

        public void HideWidget()
        {
            SavePosition();
            Hide();
        }

        /// <summary>Called after the settings were saved.</summary>
        public void ApplySettings()
        {
            Topmost = AppSettings.WidgetTopmost;
        }

        private void PlaceWindow()
        {
            if (AppSettings.WidgetPositionSet)
            {
                double x = AppSettings.WidgetX;
                double y = AppSettings.WidgetY;
                double left = SystemParameters.VirtualScreenLeft;
                double top = SystemParameters.VirtualScreenTop;
                double width = SystemParameters.VirtualScreenWidth;
                double height = SystemParameters.VirtualScreenHeight;

                // Only reuse the saved spot if it is still on a screen (a monitor may have been unplugged).
                if (x > left - 100 && x < left + width - 100 && y > top - 20 && y < top + height - 60)
                {
                    Left = x;
                    Top = y;
                    return;
                }
            }

            Rect work = SystemParameters.WorkArea;
            Left = work.Left + (work.Width - Width) / 2;
            Top = work.Top + work.Height * 0.16;
        }

        private void SavePosition()
        {
            AppSettings.WidgetX = (int)Left;
            AppSettings.WidgetY = (int)Top;
            AppSettings.WidgetPositionSet = true;

            try { AppSettings.Save(); } catch (Exception ex) { AppLog.Write("Could not save widget position: " + ex.Message); }
        }

        // ------------------------------------------------------------------
        // Window chrome
        // ------------------------------------------------------------------

        private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Dragging works on the bar itself; the language lists and buttons keep their own clicks.
            if (IsInteractive(e.OriginalSource as DependencyObject))
                return;

            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // the mouse button was released before the drag started
            }
        }

        private bool IsInteractive(DependencyObject element)
        {
            while (element != null && !ReferenceEquals(element, TopBar))
            {
                if (element is ButtonBase || element is ComboBox)
                    return true;

                element = element is System.Windows.Media.Visual
                    ? System.Windows.Media.VisualTreeHelper.GetParent(element)
                    : LogicalTreeHelper.GetParent(element);
            }

            return false;
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            HideWidget();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (CmbFrom.IsDropDownOpen || CmbTo.IsDropDownOpen)
                    return; // Esc closes the open list first

                e.Handled = true;
                HideWidget();
                return;
            }

            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0 && TxtInput.IsKeyboardFocusWithin)
            {
                e.Handled = true; // Enter translates now; Shift+Enter adds a new line
                debounce.Stop();
                _ = TranslateNowAsync();
            }
        }

        // ------------------------------------------------------------------
        // Languages
        // ------------------------------------------------------------------

        private void BuildLanguageLists()
        {
            string from = CmbFrom.SelectedValue as string ?? AppSettings.WidgetSourceLang;
            string to = CmbTo.SelectedValue as string ?? AppSettings.WidgetTargetLang;

            bool wasReady = ready;
            ready = false; // rebuilding the lists must not start a translation

            var codes = AppLanguages.All.Select(l => l.Code).ToList();
            CmbFrom.ItemsSource = new[] { "auto" }.Concat(codes).Select(c => new LanguageChoice(c)).ToList();
            CmbTo.ItemsSource = codes.Select(c => new LanguageChoice(c)).ToList();

            CmbFrom.SelectedValue = from;
            CmbTo.SelectedValue = to;
            if (CmbFrom.SelectedIndex < 0) CmbFrom.SelectedIndex = 0;
            if (CmbTo.SelectedIndex < 0) CmbTo.SelectedIndex = 1;

            ready = wasReady;
        }

        private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!ready)
                return;

            AppSettings.WidgetSourceLang = CmbFrom.SelectedValue as string ?? "auto";
            AppSettings.WidgetTargetLang = CmbTo.SelectedValue as string ?? "tr";
            try { AppSettings.Save(); } catch (Exception ex) { AppLog.Write("Could not save widget languages: " + ex.Message); }

            if (TxtInput.Text.Trim().Length > 0)
            {
                debounce.Stop();
                _ = TranslateNowAsync();
            }
        }

        private void BtnSwap_Click(object sender, RoutedEventArgs e)
        {
            string from = CmbFrom.SelectedValue as string ?? "auto";
            string to = CmbTo.SelectedValue as string ?? "en";

            // With "detect language" there is no fixed source: use what was detected last, or any other language.
            if (from == "auto")
                from = !string.IsNullOrEmpty(lastDetected) && lastDetected != to ? lastDetected : (to == "en" ? "tr" : "en");

            ready = false;
            CmbFrom.SelectedValue = to;
            CmbTo.SelectedValue = from;
            ready = true;

            OnLanguageChanged(this, null);
        }

        // ------------------------------------------------------------------
        // Translating
        // ------------------------------------------------------------------

        private void CancelPending()
        {
            requestId++;
            cts?.Cancel();
            cts = null;
        }

        private async Task TranslateNowAsync()
        {
            string text = TxtInput.Text.Trim();

            CancelPending();
            if (text.Length == 0)
            {
                ClearResults();
                return;
            }

            int id = ++requestId;
            var source = new CancellationTokenSource();
            cts = source;
            CancellationToken ct = source.Token;

            string from = CmbFrom.SelectedValue as string ?? "auto";
            string to = CmbTo.SelectedValue as string ?? "en";

            if (from != "auto" && from == to)
            {
                ShowTranslation(text, null); // nothing to translate
                return;
            }

            ShowStatus(Loc.T("popup.translating"), false);

            try
            {
                if (AppSettings.WidgetDictionary && IsSingleWord(text))
                {
                    try
                    {
                        DictionaryResult result = await dictionaryService.LookupAsync(text, from, to, ct);
                        if (id != requestId) return;

                        if (!result.IsEmpty)
                        {
                            lastDetected = result.DetectedSource;
                            ShowTranslation(result.Translation, result);
                            return;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Write("Dictionary lookup failed: " + ex.Message); // fall back to a plain translation below
                    }
                }

                var translated = await translationService.TranslateTextAsync(
                    text, to, from == "auto" ? null : from, AppSettings.SelectedApi);
                if (id != requestId) return;

                ShowTranslation(translated.Text, null);
            }
            catch (Exception ex)
            {
                if (id != requestId) return;

                AppLog.Write("Quick translate failed: " + ex.Message);
                ShowStatus(Loc.T("err.network"), true);
            }
        }

        private static bool IsSingleWord(string text) =>
            text.Length <= 40 && !text.Any(char.IsWhiteSpace);

        // ------------------------------------------------------------------
        // Showing results
        // ------------------------------------------------------------------

        private void ClearResults()
        {
            ResultsScroll.Visibility = Visibility.Collapsed;
            PanelDetails.Children.Clear();
            TxtTranslation.Text = "";
        }

        private void ShowStatus(string message, bool isError)
        {
            HeaderGrid.Visibility = Visibility.Collapsed;
            PanelDetails.Children.Clear();

            TxtStatus.Text = message;
            TxtStatus.Foreground = (Brush)FindResource(isError ? "Danger" : "TextMuted");
            TxtStatus.Visibility = Visibility.Visible;
            ResultsScroll.Visibility = Visibility.Visible;
        }

        private void ShowTranslation(string translation, DictionaryResult details)
        {
            bool hasDetails = details != null && details.Groups.Count > 0;
            if (string.IsNullOrWhiteSpace(translation) && !hasDetails)
            {
                ShowStatus(Loc.T("widget.noresult"), false);
                return;
            }

            TxtStatus.Visibility = Visibility.Collapsed;
            HeaderGrid.Visibility = Visibility.Visible;
            TxtTranslation.Text = translation;

            PanelDetails.Children.Clear();
            if (details != null)
                BuildDetails(details);

            ResultsScroll.Visibility = Visibility.Visible;
            ResultsScroll.ScrollToTop();
        }

        private void BuildDetails(DictionaryResult details)
        {
            Brush accent = (Brush)FindResource("Accent");
            Brush primary = (Brush)FindResource("TextPrimary");
            Brush secondary = (Brush)FindResource("TextSecondary");
            Brush muted = (Brush)FindResource("TextMuted");

            // Other translations, grouped by word type: "noun  house, home, dwelling"
            foreach (DictionaryGroup group in details.Groups.Take(4))
            {
                var row = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };

                row.Children.Add(new TextBlock
                {
                    Text = PartOfSpeechName(group.PartOfSpeech),
                    Foreground = accent,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold
                });

                row.Children.Add(new TextBlock
                {
                    Text = string.Join(", ", group.Terms.Take(8)),
                    Foreground = primary,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0)
                });

                PanelDetails.Children.Add(row);
            }

            if (details.Definitions.Count > 0)
            {
                PanelDetails.Children.Add(Heading(Loc.T("widget.meanings"), muted));

                foreach (string definition in details.Definitions.Take(3))
                {
                    PanelDetails.Children.Add(new TextBlock
                    {
                        Text = "\u2022 " + definition,
                        Foreground = secondary,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 3, 0, 0)
                    });
                }
            }

            if (!string.IsNullOrWhiteSpace(details.Example))
            {
                PanelDetails.Children.Add(Heading(Loc.T("widget.examples"), muted));

                PanelDetails.Children.Add(new TextBlock
                {
                    Text = details.Example,
                    Foreground = secondary,
                    FontStyle = FontStyles.Italic,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0)
                });
            }
        }

        private static TextBlock Heading(string text, Brush brush) => new TextBlock
        {
            Text = text,
            Foreground = brush,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 14, 0, 0)
        };

        private static string PartOfSpeechName(string partOfSpeech)
        {
            if (string.IsNullOrEmpty(partOfSpeech))
                return "";

            string key = "pos." + partOfSpeech.ToLowerInvariant();
            string name = Loc.T(key);
            return name == key ? partOfSpeech : name; // unknown word type: show it as the service named it
        }

        private void BtnCopy_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(TxtTranslation.Text))
                return;

            try
            {
                System.Windows.Clipboard.SetText(TxtTranslation.Text);
            }
            catch
            {
                return; // clipboard briefly locked by another app
            }

            LocBind.Set(BtnCopy, ContentControl.ContentProperty, "widget.copied");
            copiedTimer.Stop();
            copiedTimer.Start();
        }
    }
}
