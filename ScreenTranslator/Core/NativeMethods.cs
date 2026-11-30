#nullable disable
using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ScreenTranslator
{
    internal static class NativeMethods
    {
        public const uint ModAlt = 0x0001;
        public const uint ModControl = 0x0002;
        public const uint ModShift = 0x0004;
        public const uint ModWin = 0x0008;
        public const uint ModNoRepeat = 0x4000;

        public const int GwlExStyle = -20;
        public const int WsExTransparent = 0x00000020;
        public const int WsExToolWindow = 0x00000080;
        public const int WsExNoActivate = 0x08000000;
        public const uint WdaNone = 0x00000000;
        public const uint WdaExcludeFromCapture = 0x00000011; // Windows 10 2004+

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        /// <summary>System DPI scale (1.0 = 96 dpi). Screen pixels / this = WPF device-independent units.</summary>
        public static double SystemDpiScale()
        {
            try
            {
                using (var g = System.Drawing.Graphics.FromHwnd(IntPtr.Zero))
                    return g.DpiX / 96.0;
            }
            catch
            {
                return 1.0;
            }
        }

        /// <summary>Makes the window's title bar dark (Windows 10 1809+ / Windows 11). Silently does nothing elsewhere.</summary>
        public static void UseDarkTitleBar(Window window)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero) return;

                int enabled = 1;
                // 20 = DWMWA_USE_IMMERSIVE_DARK_MODE, 19 = the same attribute on pre-2004 Windows 10 builds
                if (DwmSetWindowAttribute(hwnd, 20, ref enabled, sizeof(int)) != 0)
                    DwmSetWindowAttribute(hwnd, 19, ref enabled, sizeof(int));
            }
            catch
            {
                // Cosmetic only.
            }
        }

        /// <summary>Checks whether another application already owns this key combination.</summary>
        public static bool IsHotkeyAvailable(IntPtr hwnd, uint modifiers, uint vk)
        {
            const int TestId = 9100;
            if (!RegisterHotKey(hwnd, TestId, modifiers | ModNoRepeat, vk))
                return false;

            UnregisterHotKey(hwnd, TestId);
            return true;
        }
    }
}
