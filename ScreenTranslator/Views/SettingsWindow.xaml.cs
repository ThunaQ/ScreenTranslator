#nullable disable
using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Brush = System.Windows.Media.Brush;
using ComboBox = System.Windows.Controls.ComboBox;
using RadioButton = System.Windows.Controls.RadioButton;

namespace ScreenTranslator
{
    public partial class SettingsWindow : Window
    {
        // Each shortcut box and the hint text that sits next to it.
        private readonly (HotkeyRecorder Recorder, TextBlock Hint)[] recorders;

        /// <param name="firstRun">True for the very first start: shows a welcome header instead of "Settings".</param>
        public SettingsWindow(bool firstRun = false)
        {
            InitializeComponent();

            // Keep the window inside small screens; each tab scrolls when it doesn't fit.
            Height = Math.Min(Height, SystemParameters.WorkArea.Height - 30);

            SourceInitialized += (s, e) => NativeMethods.UseDarkTitleBar(this);
            Loaded += (s, e) => Activate();

            if (firstRun)
            {
                LocBind.Set(TxtTitle, TextBlock.TextProperty, "welcome.title");
                LocBind.Set(TxtSubtitle, TextBlock.TextProperty, "welcome.subtitle");
            }

            CmbUiLang.ItemsSource = Loc.Languages;
            CmbUiLang.SelectedValue = Loc.Current;
            if (CmbUiLang.SelectedIndex < 0) CmbUiLang.SelectedIndex = 0;

            CmbSourceLang.ItemsSource = AppLanguages.All;
            CmbTargetLang.ItemsSource = AppLanguages.All;
            CmbSubSource.ItemsSource = AppLanguages.All;
            CmbSubLang.ItemsSource = AppLanguages.All;
            CmbSubMode.ItemsSource = SubtitleModes.All;

            CmbApi.SelectedIndex = AppSettings.SelectedApi == "Yandex" ? 1 : 0;
            CmbSourceLang.SelectedValue = AppSettings.SourceLang;
            CmbTargetLang.SelectedValue = AppSettings.TargetLang;
            CmbSubSource.SelectedValue = AppSettings.SubtitleSourceLang;
            CmbSubLang.SelectedValue = AppSettings.SubtitleTargetLang;
            CmbSubMode.SelectedValue = AppSettings.SubtitleMode;
            if (CmbSourceLang.SelectedIndex < 0) CmbSourceLang.SelectedIndex = 0;
            if (CmbTargetLang.SelectedIndex < 0) CmbTargetLang.SelectedIndex = 1;
            if (CmbSubSource.SelectedIndex < 0) CmbSubSource.SelectedIndex = 0;
            if (CmbSubLang.SelectedIndex < 0) CmbSubLang.SelectedIndex = 1;
            if (CmbSubMode.SelectedIndex < 0) CmbSubMode.SelectedIndex = 0;

            ChkAutoDetect.IsChecked = AppSettings.AutoDetectSource;
            ChkStartUp.IsChecked = AppSettings.AutoStart;
            ChkKeepHistory.IsChecked = AppSettings.KeepHistory;
            ChkInPlace.IsChecked = AppSettings.CaptureInPlace;
            ChkWidgetTopmost.IsChecked = AppSettings.WidgetTopmost;
            ChkWidgetDictionary.IsChecked = AppSettings.WidgetDictionary;
            ChkSubInCaptures.IsChecked = AppSettings.SubtitleInCaptures;

            SldSize.Value = AppSettings.SubtitleFontSize;
            UpdateSliderLabel();
            UpdateSubtitleHint();
            UpdateAreaInfo();

            // The three shortcut boxes.
            RecCapture.DefaultModifiers = AppSettings.DefaultHotkeyModifiers;
            RecCapture.DefaultVirtualKey = AppSettings.DefaultHotkeyKey;
            RecCapture.SetHotkey(AppSettings.HotkeyModifiers, AppSettings.HotkeyKey);

            RecSubtitle.DefaultModifiers = AppSettings.DefaultSubtitleHotkeyModifiers;
            RecSubtitle.DefaultVirtualKey = AppSettings.DefaultSubtitleHotkeyKey;
            RecSubtitle.SetHotkey(AppSettings.SubtitleHotkeyModifiers, AppSettings.SubtitleHotkeyKey);

            RecWidget.DefaultModifiers = AppSettings.DefaultWidgetHotkeyModifiers;
            RecWidget.DefaultVirtualKey = AppSettings.DefaultWidgetHotkeyKey;
            RecWidget.SetHotkey(AppSettings.WidgetHotkeyModifiers, AppSettings.WidgetHotkeyKey);

            recorders = new[]
            {
                (RecCapture, TxtCaptureHint),
                (RecSubtitle, TxtSubtitleHotkeyHint),
                (RecWidget, TxtWidgetHotkeyHint),
            };

            foreach (var pair in recorders)
            {
                TextBlock hint = pair.Hint;
                hint.Text = Loc.T("hotkey.hint.default");
                pair.Recorder.StateChanged += state =>
                {
                    hint.Text = Loc.T(HintKey(state));
                    if (state == HotkeyState.Recorded)
                        HideError();
                };
            }

            UpdateLanguageState();
            UpdateSubtitleSourceNote();

            // Wired after the initial values are set so they don't fire during setup.
            CmbSourceLang.SelectionChanged += (s, e) => UpdateLanguageState();
            CmbSubSource.SelectionChanged += (s, e) => UpdateSubtitleSourceNote();
            ChkAutoDetect.Checked += (s, e) => UpdateLanguageState();
            ChkAutoDetect.Unchecked += (s, e) => UpdateLanguageState();
            SldSize.ValueChanged += (s, e) => UpdateSliderLabel();
            CmbUiLang.SelectionChanged += CmbUiLang_SelectionChanged;

            // Each tab starts at its top.
            TabGeneral.Checked += (s, e) => Scroller.ScrollToTop();
            TabSubtitles.Checked += (s, e) => Scroller.ScrollToTop();
            TabWidget.Checked += (s, e) => Scroller.ScrollToTop();
        }

        private static string HintKey(HotkeyState state)
        {
            switch (state)
            {
                case HotkeyState.Recording: return "hotkey.hint.recording";
                case HotkeyState.NeedsModifier: return "hotkey.hint.modifier";
                case HotkeyState.Recorded: return "hotkey.hint.recorded";
                default: return "hotkey.hint.default";
            }
        }

        // ------------------------------------------------------------------
        // Interface language (applies instantly, no Save needed)
        // ------------------------------------------------------------------

        private void CmbUiLang_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            string code = CmbUiLang.SelectedValue as string;
            if (!Loc.IsSupported(code) || code == Loc.Current)
                return;

            // Raises Loc.LanguageChanged: every {local:Loc ...} text in every open window and the tray menu update now.
            AppSettings.UiLanguage = code;

            // Remember the choice right away; the other pending changes still wait for "Save changes".
            try { AppSettings.Save(); } catch (Exception ex) { AppLog.Write("Could not save language: " + ex.Message); }

            RefreshLanguageLists();
            UpdateSubtitleHint();
            UpdateAreaInfo();
            UpdateSubtitleSourceNote();

            foreach (var pair in recorders)
                pair.Hint.Text = Loc.T(HintKey(pair.Recorder.IsKeyboardFocusWithin ? HotkeyState.Recording : HotkeyState.Idle));

            HideError();
        }

        /// <summary>Language and mode names come from code, so those lists are rebuilt in the new language.</summary>
        private void RefreshLanguageLists()
        {
            ResetList(CmbSourceLang, AppLanguages.All);
            ResetList(CmbTargetLang, AppLanguages.All);
            ResetList(CmbSubSource, AppLanguages.All);
            ResetList(CmbSubLang, AppLanguages.All);
            ResetList(CmbSubMode, SubtitleModes.All);
            UpdateLanguageState();
        }

        private static void ResetList(ComboBox box, System.Collections.IEnumerable items)
        {
            object selected = box.SelectedValue;
            box.ItemsSource = null;
            box.ItemsSource = items;
            box.SelectedValue = selected;
        }

        // ------------------------------------------------------------------
        // General tab: languages
        // ------------------------------------------------------------------

        private void UpdateLanguageState()
        {
            bool auto = ChkAutoDetect.IsChecked == true;
            CmbSourceLang.IsEnabled = !auto;
            BtnSwap.IsEnabled = !auto;

            if (auto)
            {
                bool anyInstalled = AppLanguages.All.Any(l => TranslationService.IsLanguageDataInstalled(l.Tess));
                if (anyInstalled)
                    ShowNote(TxtLangNote, Loc.T("note.auto"), false);
                else
                    ShowNote(TxtLangNote, Loc.T("note.nodata"), true);
                return;
            }

            var source = CmbSourceLang.SelectedItem as AppLanguage;
            if (source != null && !TranslationService.IsLanguageDataInstalled(source.Tess))
                ShowNote(TxtLangNote, Loc.T("note.missing", source.Name, source.Tess), true);
            else
                TxtLangNote.Visibility = Visibility.Collapsed;
        }

        private void ShowNote(TextBlock block, string text, bool isWarning)
        {
            block.Text = text;
            block.Foreground = (Brush)FindResource(isWarning ? "Danger" : "TextMuted");
            block.Visibility = Visibility.Visible;
        }

        private void BtnSwap_Click(object sender, RoutedEventArgs e)
        {
            object source = CmbSourceLang.SelectedValue;
            object target = CmbTargetLang.SelectedValue;
            CmbSourceLang.SelectedValue = target;
            CmbTargetLang.SelectedValue = source;
        }

        // ------------------------------------------------------------------
        // Subtitles tab
        // ------------------------------------------------------------------

        private void UpdateSliderLabel()
        {
            TxtSizeValue.Text = (int)SldSize.Value + " px";
        }

        private void UpdateSubtitleHint()
        {
            TxtSubHint.Text = Loc.T("sub.hint", AppSettings.SubtitleHotkeyDisplay);
        }

        private void UpdateAreaInfo()
        {
            TxtAreaInfo.Text = AppSettings.SubtitleAreaIsSet
                ? AppSettings.SubtitleAreaWidth + " × " + AppSettings.SubtitleAreaHeight + " px"
                : Loc.T("sub.area.unset");
        }

        private void UpdateSubtitleSourceNote()
        {
            var source = CmbSubSource.SelectedItem as AppLanguage;
            if (source != null && !TranslationService.IsLanguageDataInstalled(source.Tess))
                ShowNote(TxtSubNote, Loc.T("note.missing", source.Name, source.Tess), true);
            else
                TxtSubNote.Visibility = Visibility.Collapsed;
        }

        private void BtnChooseArea_Click(object sender, RoutedEventArgs e)
        {
            // Get out of the way so the frame can be placed over whatever is on screen.
            WindowState = WindowState.Minimized;
            try
            {
                new SubtitleAreaEditor().ShowDialog();
            }
            finally
            {
                WindowState = WindowState.Normal;
                Activate();
            }

            UpdateAreaInfo();
        }

        // ------------------------------------------------------------------
        // Save
        // ------------------------------------------------------------------

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            var source = CmbSourceLang.SelectedItem as AppLanguage ?? AppLanguages.All[0];
            var target = CmbTargetLang.SelectedItem as AppLanguage ?? AppLanguages.All[1];
            var subtitleSource = CmbSubSource.SelectedItem as AppLanguage ?? AppLanguages.All[0];
            var subtitleTarget = CmbSubLang.SelectedItem as AppLanguage ?? AppLanguages.All[1];
            var subtitleMode = CmbSubMode.SelectedItem as SubtitleModeOption ?? SubtitleModes.All[0];
            bool auto = ChkAutoDetect.IsChecked == true;

            if (!auto && source.Code == target.Code)
            {
                TabGeneral.IsChecked = true;
                ShowError(Loc.T("err.samelang"));
                return;
            }

            if (subtitleSource.Code == subtitleTarget.Code)
            {
                TabSubtitles.IsChecked = true;
                ShowError(Loc.T("err.samelang"));
                return;
            }

            // Two actions can't share one shortcut.
            if (SameHotkey(RecCapture, RecSubtitle) || SameHotkey(RecCapture, RecWidget) || SameHotkey(RecSubtitle, RecWidget))
            {
                ShowError(Loc.T("err.hotkeysame"));
                return;
            }

            // A shortcut the user changed must not already belong to another app.
            IntPtr handle = new WindowInteropHelper(this).EnsureHandle();
            if (!CheckAvailable(handle, RecCapture, AppSettings.HotkeyModifiers, AppSettings.HotkeyKey, TabGeneral) ||
                !CheckAvailable(handle, RecSubtitle, AppSettings.SubtitleHotkeyModifiers, AppSettings.SubtitleHotkeyKey, TabSubtitles) ||
                !CheckAvailable(handle, RecWidget, AppSettings.WidgetHotkeyModifiers, AppSettings.WidgetHotkeyKey, TabWidget))
                return;

            AppSettings.SelectedApi = CmbApi.SelectedIndex == 1 ? "Yandex" : "Google";
            AppSettings.SourceLang = source.Code;
            AppSettings.TargetLang = target.Code;
            AppSettings.AutoDetectSource = auto;
            AppSettings.AutoStart = ChkStartUp.IsChecked == true;
            AppSettings.CaptureInPlace = ChkInPlace.IsChecked == true;
            AppSettings.KeepHistory = ChkKeepHistory.IsChecked == true;
            if (!AppSettings.KeepHistory)
                TranslationHistory.Clear(); // turning it off also forgets what was already kept
            AppSettings.HotkeyModifiers = RecCapture.Modifiers;
            AppSettings.HotkeyKey = RecCapture.VirtualKey;

            AppSettings.SubtitleSourceLang = subtitleSource.Code;
            AppSettings.SubtitleTargetLang = subtitleTarget.Code;
            AppSettings.SubtitleMode = subtitleMode.Code;
            AppSettings.SubtitleFontSize = (int)SldSize.Value;
            AppSettings.SubtitleInCaptures = ChkSubInCaptures.IsChecked == true;
            AppSettings.SubtitleHotkeyModifiers = RecSubtitle.Modifiers;
            AppSettings.SubtitleHotkeyKey = RecSubtitle.VirtualKey;

            AppSettings.WidgetHotkeyModifiers = RecWidget.Modifiers;
            AppSettings.WidgetHotkeyKey = RecWidget.VirtualKey;
            AppSettings.WidgetTopmost = ChkWidgetTopmost.IsChecked == true;
            AppSettings.WidgetDictionary = ChkWidgetDictionary.IsChecked == true;

            try
            {
                AppSettings.Save();
            }
            catch (Exception ex)
            {
                ShowError(Loc.T("err.save", ex.Message));
                return;
            }

            DialogResult = true;
        }

        private static bool SameHotkey(HotkeyRecorder a, HotkeyRecorder b) =>
            a.Modifiers == b.Modifiers && a.VirtualKey == b.VirtualKey;

        private bool CheckAvailable(IntPtr handle, HotkeyRecorder recorder, uint currentModifiers, uint currentKey, RadioButton tab)
        {
            bool changed = recorder.Modifiers != currentModifiers || recorder.VirtualKey != currentKey;
            if (!changed || NativeMethods.IsHotkeyAvailable(handle, recorder.Modifiers, recorder.VirtualKey))
                return true;

            tab.IsChecked = true;
            ShowError(Loc.T("err.hotkeyused", AppSettings.FormatHotkey(recorder.Modifiers, recorder.VirtualKey)));
            return false;
        }

        private void ShowError(string message)
        {
            TxtError.Text = message;
            TxtError.Visibility = Visibility.Visible;
        }

        private void HideError()
        {
            TxtError.Visibility = Visibility.Collapsed;
        }
    }
}
