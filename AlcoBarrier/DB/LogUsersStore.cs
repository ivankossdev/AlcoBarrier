using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace AlcoBarrier
{
    /// <summary>
    /// Журнал замеров с месячной ротацией.
    /// ДОБАВЛЕНО: активная база — loguser-YYYY-MM.db; при смене месяца создаётся новый файл,
    /// предыдущие остаются на диске как архив. При первом запуске старая общая loguser.db
    /// раскладывается по месяцам согласно дате записей.
    /// </summary>
    internal sealed class LogUsersStore
    {
        private const string BaseName = "loguser";

        private readonly string _dataPath;
        private readonly string _legacyDeviceIp;
        private readonly object _lock = new object();

        private string _currentMonth;
        private LogUsersDB _current;

        public LogUsersStore(string dataPath, string legacyDeviceIp = null)
        {
            _dataPath = dataPath;
            _legacyDeviceIp = string.IsNullOrWhiteSpace(legacyDeviceIp) ? null : legacyDeviceIp.Trim();

            MigrateLegacyDatabase();
            EnsureCurrentMonth();
            DedupeMonthlyArchives();
        }

        /// <summary>Имя активного файла (loguser-YYYY-MM.db).</summary>
        public string CurrentFileName
        {
            get
            {
                lock (_lock)
                {
                    return _currentMonth == null ? string.Empty : $"{BaseName}-{_currentMonth}.db";
                }
            }
        }

        public bool WriteRow(string[] rows, string memaddr = null, string deviceIp = null)
        {
            lock (_lock)
            {
                // Проверка на каждом замере: приложение может работать без перезапуска
                // несколько месяцев, база должна переключиться сама.
                EnsureCurrentMonth();
                return _current.WriteRow(rows, memaddr, deviceIp);
            }
        }

        /// <summary>Записи текущего месяца для окна журнала.</summary>
        public List<string[]> ReadRows()
        {
            lock (_lock)
            {
                EnsureCurrentMonth();
                return _current.ReadRows();
            }
        }

        /// <summary>Месяцы, для которых есть база loguser-YYYY-MM.db, новые первыми.</summary>
        public List<string> GetAvailableMonths()
        {
            var months = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            try
            {
                foreach (string file in Directory.GetFiles(_dataPath, BaseName + "-????-??.db"))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    string month = name.Substring(BaseName.Length + 1);
                    if (IsMonth(month) && seen.Add(month))
                        months.Add(month);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("loguser: не удалось получить список месячных баз", ex);
            }

            string current = DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (seen.Add(current))
                months.Add(current);

            months.Sort(StringComparer.Ordinal);
            months.Reverse();
            return months;
        }

        /// <summary>Записи выбранного месяца (архива) с необязательным фильтром по дню.</summary>
        public List<string[]> ReadRows(string month, string day)
        {
            if (!IsMonth(month))
                throw new ArgumentException($"Некорректный месяц: {month}", nameof(month));

            lock (_lock)
            {
                if (string.Equals(month, DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                        StringComparison.Ordinal))
                {
                    EnsureCurrentMonth();
                    return _current.ReadRows(day);
                }

                var archive = new LogUsersDB(BaseName + "-" + month) { Path = _dataPath };
                return archive.ReadRows(day);
            }
        }

        public List<string> ReadDays(string month)
        {
            if (!IsMonth(month))
                return new List<string>();

            lock (_lock)
            {
                if (string.Equals(month, DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                        StringComparison.Ordinal))
                {
                    EnsureCurrentMonth();
                    return _current.ReadDays();
                }

                var archive = new LogUsersDB(BaseName + "-" + month) { Path = _dataPath };
                return archive.ReadDays();
            }
        }

        private static bool IsMonth(string month)
        {
            return DateTime.TryParseExact(month + "-01", "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
        }

        private void EnsureCurrentMonth()
        {
            string month = DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (string.Equals(month, _currentMonth, StringComparison.Ordinal))
                return;

            var database = new LogUsersDB(BaseName + "-" + month) { Path = _dataPath };
            database.CreateDB();
            database.EnsureDeviceColumn(_legacyDeviceIp);
            database.DedupeLegacyRows();

            _current = database;
            _currentMonth = month;

            Logger.Info($"loguser: активная база {BaseName}-{month}.db");
        }

        /// <summary>
        /// Разовая очистка дублей в старых месячных архивах. Сами архивы не удаляются:
        /// это журнал замеров. Перед удалением каждого файла создаётся резервная копия.
        /// </summary>
        private void DedupeMonthlyArchives()
        {
            try
            {
                foreach (string file in Directory.GetFiles(_dataPath, BaseName + "-????-??.db"))
                {
                    string name = Path.GetFileNameWithoutExtension(file);
                    if (string.Equals(name, BaseName + "-" + _currentMonth, StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        var archive = new LogUsersDB(name) { Path = _dataPath };
                        archive.CreateDB();
                        archive.EnsureDeviceColumn(_legacyDeviceIp);
                        archive.DedupeLegacyRows();
                    }
                    catch (Exception ex)
                    {
                        Logger.Error($"loguser: не удалось проверить архив {name}", ex);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error("loguser: не удалось проверить месячные архивы", ex);
            }
        }

        /// <summary>
        /// Однократный перенос старой общей базы loguser.db в месячные файлы.
        /// Сначала база переименовывается в резервную копию, чтобы миграция
        /// не повторилась и не задвоила записи, затем записи раскладываются по месяцам.
        /// </summary>
        private void MigrateLegacyDatabase()
        {
            string legacyPath = Path.Combine(_dataPath, BaseName + ".db");
            if (!File.Exists(legacyPath))
                return;

            try
            {
                var legacy = new LogUsersDB(BaseName) { Path = _dataPath };
                legacy.Checkpoint();

                string backupName = BaseName + "-migrated-" +
                                    DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                string backupPath = Path.Combine(_dataPath, backupName + ".db");

                // Microsoft.Data.Sqlite держит соединения в пуле: после Checkpoint файл
                // остаётся занятым, и File.Move падает. Сбрасываем пул перед перемещением.
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

                File.Move(legacyPath, backupPath);
                DeleteIfExists(legacyPath + "-wal");
                DeleteIfExists(legacyPath + "-shm");

                var source = new LogUsersDB(backupName) { Path = _dataPath };
                List<string[]> rows = source.ExportRows();

                foreach (string[] row in rows)
                {
                    string month = MonthOf(row[0]);
                    var target = new LogUsersDB(BaseName + "-" + month) { Path = _dataPath };
                    target.CreateDB();
                    target.WriteRow(row);
                }

                Logger.Info($"loguser: старая база разложена по месяцам ({rows.Count} записей), " +
                            $"резервная копия {Path.GetFileName(backupPath)}");
            }
            catch (Exception ex)
            {
                Logger.Error("loguser: не удалось разложить старую базу по месяцам", ex);
            }
        }

        /// <summary>Месяц записи (yyyy-MM) по дате замера; при некорректной дате — текущий месяц.</summary>
        private static string MonthOf(string date)
        {
            if (!string.IsNullOrWhiteSpace(date) && date.Length >= 7)
            {
                string candidate = date.Substring(0, 7);
                if (DateTime.TryParseExact(candidate + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out _))
                {
                    return candidate;
                }
            }

            return DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        }

        private static void DeleteIfExists(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // Не критично: осиротевший WAL-файл не влияет на новую базу.
            }
        }
    }
}
