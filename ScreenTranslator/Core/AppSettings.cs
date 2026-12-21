#nullable disable
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Input;

namespace ScreenTranslator
{
    public sealed class AppLanguage
    {
        public AppLanguage(string code, string tess)
        {
            Code = code;
            Tess = tess;
        }

        /// <summary>Code sent to the translation API (en, tr, ...).</summary>
        public string Code { get; }

        /// <summary>Tesseract traineddata name (eng, tur, ...).</summary>
        public string Tess { get; }

        /// <summary>Display name in the current interface language.</summary>
        public string Name => Loc.T("lang." + Code);
    }

    public static class AppLanguages
    {
        public static readonly IReadOnlyList<AppLanguage> All = new[]
        {
            new AppLanguage("en", "eng"),
            new AppLanguage("tr", "tur"),
            new AppLanguage("ru", "rus"),
            new AppLanguage("es", "spa"),
            new AppLanguage("fr", "fra"),
            new AppLanguage("it", "ita"),
            new AppLanguage("de", "deu"),
        };

        public static AppLanguage Find(string code) =>
            All.FirstOrDefault(l => string.Equals(l.Code, code, StringComparison.OrdinalIgnoreCase));
    }

    public sealed class SubtitleModeOption
    {
        public SubtitleModeOption(string code)
        {
            Code = code;
        }

        public string Code { get; }

        public string Name => Loc.T("sub.mode." + Code);
    }

    public static class SubtitleModes
    {
        public static readonly IReadOnlyList<SubtitleModeOption> All = new[]
        {
            new SubtitleModeOption("above"),
            new SubtitleModeOption("cover"),
        };
    }

    public static class AppSettings
    {
        public static string SelectedApi = "Google";
        public static string SourceLang = "en";
        public static string TargetLang = "tr";
        public static bool AutoDetectSource = false;
        public static bool AutoStart = true; // new installs start with Windows unless the user turns it off
        public static bool FirstRunCompleted = false;
        public static bool KeepHistory = true;           // remember recent translations in the History window
        // Experimental, off by default: draw the screen translation over the original text instead of in the bubble.
        // Saved under a new name so the earlier "on" default of the first version does not carry over.
        public static bool CaptureInPlace = false;

        // Subtitle translation
        public static string SubtitleTargetLang = "tr";
        public static string SubtitleMode = "above";   // "above" = translation over the original, "cover" = replaces it
        public static string SubtitleSourceLang = "en"; // language the subtitles are written in
        public static bool SubtitleInCaptures = false;  // show the translation in screenshots and recordings

        // The frame the user placed over the subtitles, in screen pixels. Width 0 = not chosen yet.
        public static int SubtitleAreaX, SubtitleAreaY, SubtitleAreaWidth, SubtitleAreaHeight;
        public static bool SubtitleAreaIsSet => SubtitleAreaWidth >= 40 && SubtitleAreaHeight >= 20;

        /// <summary>The subtitle area in screen pixels. Falls back to the lower part of the primary screen.</summary>
        public static System.Drawing.Rectangle GetSubtitleArea()
        {
            if (SubtitleAreaIsSet)
            {
                var chosen = new System.Drawing.Rectangle(SubtitleAreaX, SubtitleAreaY, SubtitleAreaWidth, SubtitleAreaHeight);
                chosen.Intersect(System.Windows.Forms.SystemInformation.VirtualScreen); // a monitor may have been unplugged
                if (chosen.Width >= 40 && chosen.Height >= 20)
                    return chosen;
            }

            System.Drawing.Rectangle screen = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            int width = (int)(screen.Width * 0.7);
            int height = (int)(screen.Height * 0.16);
            return new System.Drawing.Rectangle(
                screen.Left + (screen.Width - width) / 2,
                screen.Bottom - height - (int)(screen.Height * 0.04),
                width, height);
        }
        public static int SubtitleFontSize = 26;

        public const uint DefaultSubtitleHotkeyModifiers = NativeMethods.ModControl | NativeMethods.ModAlt;
        public const uint DefaultSubtitleHotkeyKey = 0x53; // S
        public static uint SubtitleHotkeyModifiers = DefaultSubtitleHotkeyModifiers;
        public static uint SubtitleHotkeyKey = DefaultSubtitleHotkeyKey;
        public static string SubtitleHotkeyDisplay => FormatHotkey(SubtitleHotkeyModifiers, SubtitleHotkeyKey);

        // Quick translate widget
        public const uint DefaultWidgetHotkeyModifiers = NativeMethods.ModControl | NativeMethods.ModAlt;
        public const uint DefaultWidgetHotkeyKey = 0x44; // D
        public static uint WidgetHotkeyModifiers = DefaultWidgetHotkeyModifiers;
        public static uint WidgetHotkeyKey = DefaultWidgetHotkeyKey;
        public static string WidgetHotkeyDisplay => FormatHotkey(WidgetHotkeyModifiers, WidgetHotkeyKey);

        public static bool WidgetTopmost = true;         // stay above other windows
        public static bool WidgetDictionary = true;      // list meanings when a single word is typed
        public static string WidgetSourceLang = "auto";  // "auto" or a language code
        public static string WidgetTargetLang = "tr";
        public static bool WidgetPositionSet;
        public static int WidgetX, WidgetY;              // where the user last left the box

        public const uint DefaultHotkeyModifiers = NativeMethods.ModControl | NativeMethods.ModAlt;
        public const uint DefaultHotkeyKey = 0x58; // X

        public static uint HotkeyModifiers = DefaultHotkeyModifiers;
        public static uint HotkeyKey = DefaultHotkeyKey;

        /// <summary>Interface language (en, tr). Backed by Loc so the whole app switches together.</summary>
        public static string UiLanguage
        {
            get => Loc.Current;
            set => Loc.Current = value;
        }

        /// <summary>Tesseract language of the selected source language, derived so it can never get out of sync.</summary>
        public static string TessLang => AppLanguages.Find(SourceLang)?.Tess ?? "eng";

        public static string HotkeyDisplay => FormatHotkey(HotkeyModifiers, HotkeyKey);

        private const string RunKeyPath = "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run";
        private const string AppRegistryName = "ScreenTranslator";

        private static readonly string SettingsDirectory =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenTranslator");

        private static readonly string SettingsFilePath = Path.Combine(SettingsDirectory, "settings.json");

        // Older versions wrote settings.json next to the executable.
        private static readonly string LegacySettingsFilePath =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.json");

        private sealed class SettingsData
        {
            public string SelectedApi { get; set; }
            public string SourceLang { get; set; }
            public string TargetLang { get; set; }
            public bool? AutoDetectSource { get; set; }
            public bool? AutoStart { get; set; }
            public uint? HotkeyModifiers { get; set; }
            public uint? HotkeyKey { get; set; }
            public int? ShortcutSelection { get; set; } // legacy: 0, 1, 2
            public string UiLanguage { get; set; }
            public bool? FirstRunCompleted { get; set; }
            public bool? KeepHistory { get; set; }
            public bool? InPlaceExperimental { get; set; }
            public string SubtitleTargetLang { get; set; }
            public string SubtitleMode { get; set; }
            public string SubtitleSourceLang { get; set; }
            public bool? SubtitleInCaptures { get; set; }
            public int? SubtitleAreaX { get; set; }
            public int? SubtitleAreaY { get; set; }
            public int? SubtitleAreaWidth { get; set; }
            public int? SubtitleAreaHeight { get; set; }
            public int? SubtitleFontSize { get; set; }
            public uint? SubtitleHotkeyModifiers { get; set; }
            public uint? SubtitleHotkeyKey { get; set; }
            public uint? WidgetHotkeyModifiers { get; set; }
            public uint? WidgetHotkeyKey { get; set; }
            public bool? WidgetTopmost { get; set; }
            public bool? WidgetDictionary { get; set; }
            public string WidgetSourceLang { get; set; }
            public string WidgetTargetLang { get; set; }
            public bool? WidgetPositionSet { get; set; }
            public int? WidgetX { get; set; }
            public int? WidgetY { get; set; }
        }

        /// <summary>Loads saved settings. Returns false when nothing usable was found (first run).</summary>
        public static bool Load()
        {
            string path = File.Exists(SettingsFilePath) ? SettingsFilePath
                        : File.Exists(LegacySettingsFilePath) ? LegacySettingsFilePath
                        : null;

            if (path == null)
                return false;

            try
            {
                var data = JsonSerializer.Deserialize<SettingsData>(File.ReadAllText(path));
                if (data == null)
                    return false;

                Apply(data);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ScreenTranslator] Could not read settings: {ex.Message}");
                return false;
            }

            if (path == LegacySettingsFilePath)
            {
                try { Save(); } catch { /* migration is best effort */ }
            }

            return true;
        }

        private static void Apply(SettingsData data)
        {
            if (data.SelectedApi == "Google" || data.SelectedApi == "Yandex")
                SelectedApi = data.SelectedApi;

            if (AppLanguages.Find(data.SourceLang) != null) SourceLang = data.SourceLang;
            if (AppLanguages.Find(data.TargetLang) != null) TargetLang = data.TargetLang;

            AutoDetectSource = data.AutoDetectSource ?? false;
            AutoStart = data.AutoStart ?? AutoStart;
            FirstRunCompleted = data.FirstRunCompleted ?? false;
            KeepHistory = data.KeepHistory ?? KeepHistory;
            CaptureInPlace = data.InPlaceExperimental ?? CaptureInPlace;
            if (Loc.IsSupported(data.UiLanguage)) Loc.Current = data.UiLanguage;

            if (AppLanguages.Find(data.SubtitleTargetLang) != null) SubtitleTargetLang = data.SubtitleTargetLang;
            if (data.SubtitleMode == "above" || data.SubtitleMode == "cover") SubtitleMode = data.SubtitleMode;
            if (AppLanguages.Find(data.SubtitleSourceLang) != null) SubtitleSourceLang = data.SubtitleSourceLang;
            SubtitleInCaptures = data.SubtitleInCaptures ?? SubtitleInCaptures;
            if (data.SubtitleAreaX.HasValue && data.SubtitleAreaY.HasValue && data.SubtitleAreaWidth.HasValue && data.SubtitleAreaHeight.HasValue)
            {
                SubtitleAreaX = data.SubtitleAreaX.Value;
                SubtitleAreaY = data.SubtitleAreaY.Value;
                SubtitleAreaWidth = data.SubtitleAreaWidth.Value;
                SubtitleAreaHeight = data.SubtitleAreaHeight.Value;
            }
            if (data.SubtitleFontSize.HasValue) SubtitleFontSize = Math.Max(14, Math.Min(48, data.SubtitleFontSize.Value));

            if (data.SubtitleHotkeyModifiers.HasValue && data.SubtitleHotkeyKey.HasValue &&
                data.SubtitleHotkeyModifiers.Value != 0 && data.SubtitleHotkeyKey.Value != 0)
            {
                SubtitleHotkeyModifiers = data.SubtitleHotkeyModifiers.Value;
                SubtitleHotkeyKey = data.SubtitleHotkeyKey.Value;
            }

            if (data.WidgetHotkeyModifiers.HasValue && data.WidgetHotkeyKey.HasValue &&
                data.WidgetHotkeyModifiers.Value != 0 && data.WidgetHotkeyKey.Value != 0)
            {
                WidgetHotkeyModifiers = data.WidgetHotkeyModifiers.Value;
                WidgetHotkeyKey = data.WidgetHotkeyKey.Value;
            }

            WidgetTopmost = data.WidgetTopmost ?? WidgetTopmost;
            WidgetDictionary = data.WidgetDictionary ?? WidgetDictionary;
            if (data.WidgetSourceLang == "auto" || AppLanguages.Find(data.WidgetSourceLang) != null) WidgetSourceLang = data.WidgetSourceLang;
            if (AppLanguages.Find(data.WidgetTargetLang) != null) WidgetTargetLang = data.WidgetTargetLang;
            if (data.WidgetPositionSet == true && data.WidgetX.HasValue && data.WidgetY.HasValue)
            {
                WidgetPositionSet = true;
                WidgetX = data.WidgetX.Value;
                WidgetY = data.WidgetY.Value;
            }

            if (data.HotkeyModifiers.HasValue && data.HotkeyKey.HasValue &&
                data.HotkeyModifiers.Value != 0 && data.HotkeyKey.Value != 0)
            {
                HotkeyModifiers = data.HotkeyModifiers.Value;
                HotkeyKey = data.HotkeyKey.Value;
            }
            else if (data.ShortcutSelection.HasValue)
            {
                switch (data.ShortcutSelection.Value)
                {
                    case 1:
                        HotkeyModifiers = NativeMethods.ModControl | NativeMethods.ModShift;
                        HotkeyKey = 0x43; // C
                        break;
                    case 2:
                        HotkeyModifiers = NativeMethods.ModAlt;
                        HotkeyKey = 0x5A; // Z
                        break;
                    default:
                        HotkeyModifiers = DefaultHotkeyModifiers;
                        HotkeyKey = DefaultHotkeyKey;
                        break;
                }
            }
        }

        public static void Save()
        {
            Directory.CreateDirectory(SettingsDirectory);

            var data = new SettingsData
            {
                SelectedApi = SelectedApi,
                SourceLang = SourceLang,
                TargetLang = TargetLang,
                AutoDetectSource = AutoDetectSource,
                AutoStart = AutoStart,
                HotkeyModifiers = HotkeyModifiers,
                HotkeyKey = HotkeyKey,
                UiLanguage = Loc.Current,
                FirstRunCompleted = FirstRunCompleted,
                KeepHistory = KeepHistory,
                InPlaceExperimental = CaptureInPlace,
                SubtitleTargetLang = SubtitleTargetLang,
                SubtitleMode = SubtitleMode,
                SubtitleSourceLang = SubtitleSourceLang,
                SubtitleInCaptures = SubtitleInCaptures,
                SubtitleAreaX = SubtitleAreaX,
                SubtitleAreaY = SubtitleAreaY,
                SubtitleAreaWidth = SubtitleAreaWidth,
                SubtitleAreaHeight = SubtitleAreaHeight,
                SubtitleFontSize = SubtitleFontSize,
                SubtitleHotkeyModifiers = SubtitleHotkeyModifiers,
                SubtitleHotkeyKey = SubtitleHotkeyKey,
                WidgetHotkeyModifiers = WidgetHotkeyModifiers,
                WidgetHotkeyKey = WidgetHotkeyKey,
                WidgetTopmost = WidgetTopmost,
                WidgetDictionary = WidgetDictionary,
                WidgetSourceLang = WidgetSourceLang,
                WidgetTargetLang = WidgetTargetLang,
                WidgetPositionSet = WidgetPositionSet,
                WidgetX = WidgetX,
                WidgetY = WidgetY,
            };

            File.WriteAllText(SettingsFilePath,
                JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));

            ApplyAutoStart();
        }

        private static void ApplyAutoStart()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key == null)
                        return;

                    if (AutoStart)
                    {
                        string exePath = Process.GetCurrentProcess().MainModule?.FileName;
                        if (!string.IsNullOrEmpty(exePath))
                            key.SetValue(AppRegistryName, "\"" + exePath + "\"");
                    }
                    else
                    {
                        key.DeleteValue(AppRegistryName, false);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ScreenTranslator] Could not update the startup entry: {ex.Message}");
            }
        }

        public static string FormatHotkey(uint modifiers, uint vk)
        {
            var parts = new List<string>();
            if ((modifiers & NativeMethods.ModControl) != 0) parts.Add("Ctrl");
            if ((modifiers & NativeMethods.ModAlt) != 0) parts.Add("Alt");
            if ((modifiers & NativeMethods.ModShift) != 0) parts.Add("Shift");
            if ((modifiers & NativeMethods.ModWin) != 0) parts.Add("Win");

            Key key = KeyInterop.KeyFromVirtualKey((int)vk);
            parts.Add(KeyName(key));
            return string.Join(" + ", parts);
        }

        private static string KeyName(Key key)
        {
            if (key >= Key.D0 && key <= Key.D9) return ((int)key - (int)Key.D0).ToString();
            if (key >= Key.NumPad0 && key <= Key.NumPad9) return "Num " + ((int)key - (int)Key.NumPad0);

            switch (key)
            {
                case Key.Return: return "Enter";
                case Key.Prior: return "Page Up";
                case Key.Next: return "Page Down";
                case Key.Back: return "Backspace";
                case Key.Capital: return "Caps Lock";
                case Key.Oem3: return "`";
                case Key.OemPlus: return "+";
                case Key.OemMinus: return "-";
                case Key.OemComma: return ",";
                case Key.OemPeriod: return ".";
                default: return key.ToString();
            }
        }
    }
}
