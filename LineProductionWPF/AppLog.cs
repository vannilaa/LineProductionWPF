using System.IO;

namespace LineProductionWPF
{
    /// <summary>
    /// Tiny error log for failures the app deliberately keeps going after (a refresh that will be retried, a broken
    /// settings file). %LocalAppData%\LineProductionWPF\error.log, trimmed when it grows past 1 MB. Never throws.
    /// </summary>
    public static class AppLog
    {
        private const long MaxBytes = 1024 * 1024;
        private static readonly object Gate = new object();
        private static string _last = "";   // the same failure repeated every refresh is written once

        public static string FilePath { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LineProductionWPF", "error.log");

        public static void Error(string where, Exception ex)
        {
            try
            {
                lock (Gate)
                {
                    string entry = where + ": " + ex.GetType().Name + ": " + ex.Message;
                    if (entry == _last) return;
                    _last = entry;
                    ActivityLog.Add("Error", entry);
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                    var info = new FileInfo(FilePath);
                    if (info.Exists && info.Length > MaxBytes)
                        File.Move(FilePath, FilePath + ".old", overwrite: true);
                    File.AppendAllText(FilePath,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) +
                        "  " + entry + Environment.NewLine);
                }
            }
            catch
            {
                // logging must never break the app
            }
        }
    }
}
