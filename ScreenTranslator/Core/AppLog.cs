#nullable disable
using System;
using System.IO;

namespace ScreenTranslator
{
    /// <summary>Tiny file log so silent failures can be diagnosed: %AppData%\ScreenTranslator\log.txt</summary>
    internal static class AppLog
    {
        private static readonly string LogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenTranslator", "log.txt");

        public static string FilePath => LogPath;

        public static void Write(string message)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 512 * 1024)
                    File.Delete(LogPath);

                File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message + Environment.NewLine);
            }
            catch
            {
                // logging must never break the app
            }
        }
    }
}
