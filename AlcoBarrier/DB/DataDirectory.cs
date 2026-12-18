using System;
using System.Collections.Generic;
using System.Configuration;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AlcoBarrier
{
    /// <summary>
    /// Каталоги данных и настроек.
    /// Раньше файлы БД и логов создавались в текущем рабочем каталоге процесса,
    /// поэтому запуск из другого каталога (ярлык, планировщик) создавал второй
    /// комплект баз. Теперь путь фиксирован:
    ///   * корневой и он же рабочий каталог — %ProgramData%\AlcoBarrier;
    ///   * технический ключ App.config "DataRoot" остаётся только для тестов
    ///     и портативного запуска; в диалоге настроек путь не меняется;
    ///   * устаревшее значение DataPath из settings.db один раз мигрируется
    ///     в фиксированный каталог, затем очищается;
    ///   * при первом запуске базы, лежащие рядом с exe, копируются в новый каталог.
    /// settings.db, employees.db, events.db, loguser и logs\backups лежат в RootPath.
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

        /// <summary>
        /// Каталог данных (employees/events/loguser, logs и backups). Сейчас
        /// совпадает с корневым каталогом: путь фиксирован и из настроек не меняется.
        /// </summary>
        public static string DataPath
        {
            get { return RootPath; }
        }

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

            // Инициализируем логгер до миграции и ограничения доступа: сообщения
            // миграции должны попасть в каталог logs, а не в рабочий каталог процесса.
            Logger.Initialize(LogsPath);

            RestrictAccess();
            MigrateLegacyDatabases();
        }

        /// <summary>
        /// Ограничивает доступ к каталогу данных и всем его подкаталогам.
        /// Пользователи и прочие группы (включая унаследованные ACE от ProgramData)
        /// прав не получают: только Administrators и SYSTEM. Файлы наследуют права
        /// от своих каталогов, поэтому новые БД, логи и снимки аудита тоже закрыты.
        /// </summary>
        private static void RestrictAccess()
        {
            if (!WindowsSecurity.IsAdministrator())
            {
                Logger.Warning("DataDirectory: доступ к каталогу данных не ограничен — " +
                               "требуются права администратора");
                return;
            }

            var pending = new Stack<string>();
            pending.Push(RootPath);
            bool failed = false;

            while (pending.Count > 0)
            {
                string directory = pending.Pop();
                try
                {
                    ApplyDirectorySecurity(directory);
                }
                catch (Exception ex)
                {
                    failed = true;
                    Logger.Warning($"DataDirectory: не удалось ограничить доступ к {directory}: " +
                                   $"{ex.Message}");
                    continue;
                }

                try
                {
                    foreach (string child in Directory.GetDirectories(directory))
                        pending.Push(child);
                }
                catch (Exception ex)
                {
                    failed = true;
                    Logger.Warning($"DataDirectory: не удалось перечислить подкаталоги {directory}: " +
                                   $"{ex.Message}");
                }
            }

            if (!failed)
                Logger.Info("DataDirectory: доступ к каталогу данных ограничен " +
                            "(Administrators, SYSTEM)");
        }

        private static void ApplyDirectorySecurity(string directory)
        {
            new DirectoryInfo(directory).SetAccessControl(CreateDataDirectorySecurity());
        }

        /// <summary>
        /// Новый защищённый ACL каталога данных: только Administrators и SYSTEM,
        /// наследование от ProgramData отключено. Метод вынесен для проверки в тестах.
        /// </summary>
        internal static DirectorySecurity CreateDataDirectorySecurity()
        {
            var administrators = new SecurityIdentifier(
                WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            const InheritanceFlags inheritance =
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(administrators,
                FileSystemRights.FullControl, inheritance, PropagationFlags.None,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(system,
                FileSystemRights.FullControl, inheritance, PropagationFlags.None,
                AccessControlType.Allow));
            return security;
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

        /// <summary>
        /// Старые версии позволяли менять каталог данных в настройках. Теперь путь
        /// фиксирован: один раз переносим данные из старого каталога в корневой.
        /// Существующие файлы никогда не перезаписываются.
        /// </summary>
        internal static bool MigrateLegacyDataPath(string legacyPath, out string message)
        {
            return MigrateLegacyDataPath(legacyPath, RootPath, out message);
        }

        internal static bool MigrateLegacyDataPath(string legacyPath, string targetRoot,
            out string message)
        {
            message = null;

            if (string.IsNullOrWhiteSpace(legacyPath) || string.IsNullOrWhiteSpace(targetRoot))
                return true;

            string source;
            string target;
            try
            {
                source = Path.GetFullPath(legacyPath.Trim());
                target = Path.GetFullPath(targetRoot.Trim());
            }
            catch (Exception ex)
            {
                message = $"DataDirectory: некорректный старый каталог данных '{legacyPath}': {ex.Message}";
                return false;
            }

            if (PathsEqual(source, target))
                return true;

            if (!Directory.Exists(source))
            {
                message = $"DataDirectory: старый каталог данных '{source}' не найден; " +
                          $"используется фиксированный '{target}'";
                return false;
            }

            if (HasDataDatabases(target))
            {
                message = $"DataDirectory: старый каталог данных '{source}' не перенесён — " +
                          $"в '{target}' уже есть данные; старые файлы оставлены в '{source}'";
                return false;
            }

            var databaseFiles = new List<string>();
            foreach (string pattern in new[] { "*.db", "*.db-wal", "*.db-shm" })
            {
                foreach (string file in Directory.GetFiles(source, pattern))
                {
                    if (!IsSettingsDatabase(file))
                        databaseFiles.Add(file);
                }
            }

            foreach (string file in databaseFiles)
            {
                string destination = Path.Combine(target, Path.GetFileName(file));
                if (File.Exists(destination))
                {
                    message = $"DataDirectory: старый каталог данных '{source}' не перенесён — " +
                              $"файл '{Path.GetFileName(file)}' уже есть в '{target}'";
                    return false;
                }
            }

            try
            {
                Directory.CreateDirectory(target);
                foreach (string file in databaseFiles)
                {
                    File.Copy(file, Path.Combine(target, Path.GetFileName(file)), false);
                }
            }
            catch (Exception ex)
            {
                message = $"DataDirectory: не удалось перенести базы из '{source}' в '{target}': " +
                          ex.Message;
                return false;
            }

            int logsCopied = 0;
            int logsSkipped = 0;
            int backupsCopied = 0;
            int backupsSkipped = 0;

            try
            {
                CopyMissingFiles(Path.Combine(source, "logs"), Path.Combine(target, "logs"),
                    ref logsCopied, ref logsSkipped);
                CopyMissingFiles(Path.Combine(source, "backups"), Path.Combine(target, "backups"),
                    ref backupsCopied, ref backupsSkipped);
            }
            catch (Exception ex)
            {
                message = $"DataDirectory: базы перенесены из '{source}' в '{target}', " +
                          $"но логи/аудит перенесены не полностью: {ex.Message}";
                return false;
            }

            if (databaseFiles.Count == 0 && logsCopied == 0 && backupsCopied == 0 &&
                logsSkipped == 0 && backupsSkipped == 0)
            {
                message = $"DataDirectory: старый каталог данных '{source}' пуст; " +
                          $"используется фиксированный '{target}'";
                return true;
            }

            string skipped = logsSkipped + backupsSkipped > 0
                ? $", пропущено существующих: {logsSkipped + backupsSkipped}"
                : string.Empty;
            message = $"DataDirectory: данные из старого каталога '{source}' перенесены в '{target}' " +
                      $"(файлов БД: {databaseFiles.Count}, логов: {logsCopied}, " +
                      $"аудита: {backupsCopied}{skipped})";
            return true;
        }

        private static bool HasDataDatabases(string root)
        {
            if (!Directory.Exists(root))
                return false;

            foreach (string file in Directory.GetFiles(root, "*.db"))
            {
                if (!IsSettingsDatabase(file))
                    return true;
            }

            return false;
        }

        private static bool IsSettingsDatabase(string file)
        {
            string name = Path.GetFileName(file);
            return string.Equals(name, SettingsFileName, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, SettingsFileName + "-wal", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, SettingsFileName + "-shm", StringComparison.OrdinalIgnoreCase);
        }

        private static void CopyMissingFiles(string sourceDirectory, string targetDirectory,
            ref int copied, ref int skipped)
        {
            if (!Directory.Exists(sourceDirectory))
                return;

            foreach (string sourceFile in Directory.GetFiles(sourceDirectory, "*",
                         SearchOption.AllDirectories))
            {
                string relative = sourceFile.Substring(sourceDirectory.Length)
                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string targetFile = Path.Combine(targetDirectory, relative);

                if (File.Exists(targetFile))
                {
                    skipped++;
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(targetFile));
                File.Copy(sourceFile, targetFile, false);
                copied++;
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
