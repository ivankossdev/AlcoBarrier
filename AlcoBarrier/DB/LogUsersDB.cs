using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace AlcoBarrier
{
    public class LogUsersDB : BaseSQLite
    {
        public LogUsersDB(string _NameDataBase) : base(_NameDataBase)
        {
        }

        public override string CreateDB()
        {
            // ИЗМЕНЕНО (этап 3): IF NOT EXISTS и индексы.
            string SqlCommand = $"CREATE TABLE IF NOT EXISTS loguser " +
                $"(id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, " +
                $"date TEXT NOT NULL, " +
                $"time TEXT NOT NULL, " +
                $"promille TEXT NOT NULL, " +
                $"user TEXT," +
                $"cardnum TEXT NOT NULL, " +
                $"memaddr TEXT, " +
                $"device_ip TEXT);";
            Write(SqlCommand);

            EnsureMemAddrColumn();
            EnsureDeviceColumn(null);

            Write("CREATE INDEX IF NOT EXISTS idx_loguser_date ON loguser(date);");
            Write("CREATE INDEX IF NOT EXISTS idx_loguser_cardnum ON loguser(cardnum);");
            EnsureJournalMode();

            return $"База данных {NameDataBase} создана \n";
        }

        private void EnsureMemAddrColumn()
        {
            if (HasColumn("memaddr"))
                return;

            Write("ALTER TABLE loguser ADD COLUMN memaddr TEXT;");
            Logger.Info("loguser: добавлена колонка memaddr");
        }

        /// <summary>
        /// Добавляет device_ip и переводит уникальность с memaddr на пару
        /// (device_ip, memaddr). defaultDeviceIp заполняет старые записи, у которых
        /// источник ещё не был известен.
        /// </summary>
        public void EnsureDeviceColumn(string defaultDeviceIp)
        {
            if (!HasColumn("device_ip"))
            {
                Write("ALTER TABLE loguser ADD COLUMN device_ip TEXT;");
                Logger.Info("loguser: добавлена колонка device_ip");
            }

            if (!string.IsNullOrWhiteSpace(defaultDeviceIp))
            {
                Write("UPDATE loguser SET device_ip = @ip WHERE device_ip IS NULL;",
                    ("@ip", defaultDeviceIp.Trim()));
            }

            // Старый индекс уникальности memaddr мешает одинаковым MemAddr
            // на разных устройствах.
            Write("DROP INDEX IF EXISTS ux_loguser_memaddr;");
            Write("CREATE UNIQUE INDEX IF NOT EXISTS ux_loguser_device_memaddr " +
                  "ON loguser(device_ip, memaddr) " +
                  "WHERE memaddr IS NOT NULL AND device_ip IS NOT NULL;");
        }

        /// <summary>
        /// Пишет замер. Возвращает false, если запись с таким MemAddr уже есть
        /// (повторная обработка после сбоя чекпоинта).
        /// </summary>
        public bool WriteRow(string[] rows, string memaddr = null, string deviceIp = null)
        {
            // ИЗМЕНЕНО (пункт 4): замер может прийти без кода карты (устройство не передало
            // Wiegand-код). Колонка cardnum объявлена NOT NULL, поэтому, как и раньше,
            // для таких записей сохраняем "0".
            string addr = string.IsNullOrWhiteSpace(memaddr) ? null : memaddr.Trim();
            string device = string.IsNullOrWhiteSpace(deviceIp) ? null : deviceIp.Trim();

            int affected = WriteCount(
                "INSERT OR IGNORE INTO loguser " +
                "(date, time, promille, user, cardnum, memaddr, device_ip) " +
                "VALUES (@date, @time, @promille, @user, @cardnum, @memaddr, @device);",
                ("@date", rows[0]),
                ("@time", rows[1]),
                ("@promille", rows[2]),
                ("@user", rows[3]),
                ("@cardnum", rows[4] ?? "0"),
                ("@memaddr", addr),
                ("@device", device));

            return affected > 0;
        }

        /// <summary>
        /// Записи для окна журнала: date, time, promille, user, cardnum, memaddr.
        /// Сначала самые новые. day — необязательный фильтр по дате (yyyy-MM-dd).
        /// </summary>
        public List<string[]> ReadRows(string day = null)
        {
            string memaddr = HasColumn("memaddr") ? "memaddr" : "'' AS memaddr";
            string device = HasColumn("device_ip") ? "device_ip" : "'' AS device_ip";
            string filter = string.IsNullOrWhiteSpace(day) ? string.Empty : " WHERE date = @day";
            string sql = "SELECT date, time, promille, user, cardnum, " + memaddr + ", " + device +
                         " FROM loguser" + filter +
                         " ORDER BY date DESC, time DESC, id DESC;";

            return string.IsNullOrWhiteSpace(day)
                ? ReadListArray(sql)
                : ReadListArray(sql, ("@day", day.Trim()));
        }

        /// <summary>Даты, за которые есть записи (для выбора дня).</summary>
        public List<string> ReadDays()
        {
            var days = new List<string>();
            foreach (string[] row in ReadListArray(
                         "SELECT DISTINCT date FROM loguser ORDER BY date DESC;"))
            {
                if (row.Length > 0 && !string.IsNullOrWhiteSpace(row[0]))
                    days.Add(row[0]);
            }

            return days;
        }

        private bool HasColumn(string name)
        {
            foreach (string[] column in ReadListArray("PRAGMA table_info(loguser);"))
            {
                if (column.Length > 1 &&
                    string.Equals(column[1], name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Все записи в порядке колонок WriteRow: date, time, promille, user, cardnum.
        /// Нужно для переноса старой общей базы loguser.db в месячные файлы.
        /// </summary>
        public List<string[]> ExportRows()
        {
            return ReadListArray("SELECT date, time, promille, user, cardnum FROM loguser ORDER BY id;");
        }

        public int CountRows()
        {
            string[] res = Read("SELECT COUNT(*) FROM loguser;");
            if (res == null || res[0] == null)
                return 0;

            return int.Parse(res[0], CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Разовая очистка дублей, накопленных до появления memaddr.
        /// Трогает только строки с memaddr IS NULL и делает резервную копию базы.
        /// </summary>
        public int DedupeLegacyRows()
        {
            string[] count = Read(
                "SELECT COALESCE(SUM(c - 1), 0) FROM (" +
                "SELECT COUNT(*) c FROM loguser WHERE memaddr IS NULL " +
                "GROUP BY date, time, promille, user, cardnum HAVING c > 1);");

            int duplicates = 0;
            if (count != null && count[0] != null)
                int.TryParse(count[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out duplicates);

            if (duplicates <= 0)
                return 0;

            string databasePath = System.IO.Path.Combine(Path, NameDataBase + ".db");
            string backupPath = System.IO.Path.Combine(Path,
                NameDataBase + ".backup-" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + ".db");

            try
            {
                Checkpoint();
                SqliteConnection.ClearAllPools();
                File.Copy(databasePath, backupPath, true);

                Write(
                    "DELETE FROM loguser WHERE memaddr IS NULL AND id NOT IN (" +
                    "SELECT MIN(id) FROM loguser WHERE memaddr IS NULL " +
                    "GROUP BY date, time, promille, user, cardnum);");

                Logger.Info($"loguser: удалено старых дублей {duplicates}, " +
                            $"резервная копия {System.IO.Path.GetFileName(backupPath)}");
                return duplicates;
            }
            catch (Exception ex)
            {
                Logger.Error("loguser: не удалось удалить старые дубли", ex);
                return 0;
            }
        }

        /// <summary>Сбрасывает WAL в основной файл перед перемещением базы.</summary>
        public void Checkpoint()
        {
            Write("PRAGMA wal_checkpoint(TRUNCATE);");
        }
    }
}
