using System;
using System.Globalization;
using System.IO;

namespace AlcoBarrier
{
    /// <summary>
    /// ДОБАВЛЕНО (этап C2): простой файловый логгер.
    /// Пишет в logs/alco-yyyy-MM-dd.log рядом с exe, один файл на день.
    /// Потокобезопасен (lock), при ошибке записи молчит — логирование
    /// не должно ломать приложение.
    /// </summary>
    public static class Logger
    {
        private static readonly object _lock = new object();

        // ИЗМЕНЕНО (P1): каталог логов задаётся при старте (DataDirectory.LogsPath),
        // а не берётся из текущего рабочего каталога процесса.
        private static string _logDirectory = Path.Combine(Directory.GetCurrentDirectory(), "logs");

        /// <summary>Меняет каталог логов (создаётся при первой записи).</summary>
        public static void Initialize(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
                return;

            lock (_lock)
            {
                _logDirectory = directory;
            }
        }

        public static void Info(string message) => Write("INFO", message, null);
        public static void Warning(string message) => Write("WARN", message, null);
        public static void Error(string message, Exception ex = null) => Write("ERROR", message, ex);

        /// <summary>
        /// Удаляет дневные логи старше retentionDays. Возвращает число удалённых файлов.
        /// 0 — очистка отключена. Ошибки удаления игнорируются.
        /// </summary>
        public static int CleanupOldLogs(string directory, int retentionDays)
        {
            if (retentionDays <= 0 || string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return 0;

            DateTime cutoff = DateTime.Today.AddDays(-retentionDays);
            int deleted = 0;

            foreach (string file in Directory.GetFiles(directory, "alco-*.log"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (!name.StartsWith("alco-", StringComparison.OrdinalIgnoreCase))
                    continue;

                DateTime fileDate;
                if (!DateTime.TryParseExact(name.Substring(5), "yyyy-MM-dd",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out fileDate))
                {
                    fileDate = File.GetLastWriteTime(file).Date;
                }

                if (fileDate >= cutoff)
                    continue;

                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch
                {
                    // Файл занят/нет прав — пропускаем, очистка не должна ломать приложение.
                }
            }

            return deleted;
        }

        private static void Write(string level, string message, Exception ex)
        {
            try
            {
                lock (_lock)
                {
                    if (!Directory.Exists(_logDirectory))
                        Directory.CreateDirectory(_logDirectory);

                    string logFile = Path.Combine(_logDirectory, $"alco-{DateTime.Now:yyyy-MM-dd}.log");
                    string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
                    if (ex != null)
                        line += Environment.NewLine + ex;
                    line += Environment.NewLine;

                    File.AppendAllText(logFile, line);
                }
            }
            catch
            {
                // Молча: логгер не должен бросать исключения.
            }
        }
    }
}