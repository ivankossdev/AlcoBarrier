using System;
using System.Configuration;
using System.IO;

namespace AlcoBarrier
{
    /// <summary>
    /// Каталоги данных и настроек.
    /// ДОБАВЛЕНО (P1): раньше файлы БД и логов создавались в текущем рабочем каталоге
    /// процесса, поэтому запуск из другого каталога (ярлык, планировщик) создавал второй
    /// комплект баз. Теперь:
    ///   * каталог данных по умолчанию — %ProgramData%\AlcoBarrier;
    ///   * его можно переопределить ключом App.config "DataRoot" (для портативной установки/тестов);
    ///   * путь к данным хранится в settings.db (поле DataPath) и меняется в диалоге настроек;
    ///   * при первом запуске базы, лежащие рядом с exe, копируются в новый каталог.
    /// settings.db всегда находится в корневом каталоге (RootPath), потому что из него
    /// читается DataPath.
    /// </summary>
    internal static class DataDirectory
    {
        public const string FolderName = "AlcoBarrier";
        public const string SettingsFileName = "settings.db";

        /// <summary>Корневой каталог: здесь лежит settings.db.</summary>
        public static string RootPath { get; private set; }

        /// <summary>Каталог settings.db (совпадает с корневым).</summary>
        public static string SettingsPath
        {
            get { return RootPath; }
        }

        /// <summary>Каталог данных (employees/events/loguser и logs).</summary>
        public static string DataPath { get; private set; }

        public static string LogsPath
        {
            get { return Path.Combine(DataPath, "logs"); }
        }

        /// <summary>Снимки XML перед изменениями карт в Integriti.</summary>
        public static string BackupsPath
        {
            get { return Path.Combine(DataPath, "backups"); }
        }

        public static void Initialize()
        {
            string configured = ConfigurationManager.AppSettings["DataRoot"];

            RootPath = string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), FolderName)
                : Path.GetFullPath(configured.Trim());

            Directory.CreateDirectory(RootPath);
            DataPath = RootPath;

            MigrateLegacyDatabases();
        }

        /// <summary>Применяет путь к данным из настроек (пусто — корневой каталог).</summary>
        public static void SetDataPath(string path)
        {
            string candidate = string.IsNullOrWhiteSpace(path) ? RootPath : Path.GetFullPath(path.Trim());

            try
            {
                Directory.CreateDirectory(candidate);
                DataPath = candidate;
            }
            catch (Exception ex)
            {
                // Каталог из настроек недоступен — не роняем приложение, откатываемся
                // на каталог по умолчанию и фиксируем причину в логе.
                Logger.Error($"DataDirectory: каталог данных '{candidate}' недоступен, " +
                             $"используется '{RootPath}'", ex);
                DataPath = RootPath;
            }
        }

        /// <summary>
        /// Первый запуск в новом каталоге: если settings.db ещё нет, но базы лежат
        /// рядом с exe (или в рабочем каталоге), копируем их в корневой каталог.
        /// </summary>
        private static void MigrateLegacyDatabases()
        {
            if (File.Exists(Path.Combine(RootPath, SettingsFileName)))
                return;

            foreach (string sourceDir in new[] { AppDomain.CurrentDomain.BaseDirectory, Directory.GetCurrentDirectory() })
            {
                if (string.IsNullOrWhiteSpace(sourceDir) || PathsEqual(sourceDir, RootPath))
                    continue;

                if (!File.Exists(Path.Combine(sourceDir, SettingsFileName)))
                    continue;

                try
                {
                    // Копируем и WAL-файлы: иначе незакоммиченные данные старой базы
                    // могли бы потеряться при переходе на новый каталог.
                    foreach (string pattern in new[] { "*.db", "*.db-wal", "*.db-shm" })
                    {
                        foreach (string database in Directory.GetFiles(sourceDir, pattern))
                        {
                            string target = Path.Combine(RootPath, Path.GetFileName(database));
                            if (!File.Exists(target))
                                File.Copy(database, target);
                        }
                    }

                    Logger.Info($"DataDirectory: базы данных перенесены из {sourceDir} в {RootPath}");
                }
                catch (Exception ex)
                {
                    Logger.Error($"DataDirectory: не удалось перенести базы из {sourceDir}", ex);
                }

                return;
            }
        }

        private static bool PathsEqual(string left, string right)
        {
            try
            {
                return string.Equals(
                    Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }
}
