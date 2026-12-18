using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace AlcoBarrier
{
    /// <summary>Настройка одного алкотестера.</summary>
    public sealed class AlcoDeviceSetting
    {
        public string IpAddress { get; set; }
        public string Name { get; set; }
        public string LastRecord { get; set; }

        public override string ToString()
        {
            return string.IsNullOrWhiteSpace(Name)
                ? IpAddress
                : $"{IpAddress} — {Name}";
        }
    }

    public class SettingsDB : BaseSQLite
    {
        /// <summary>Интервал периодической синхронизации по умолчанию, минуты.</summary>
        public const int DefaultSyncMinutes = 60;

        /// <summary>Сколько последних замеров держать в таблице окна по умолчанию.</summary>
        public const int DefaultGridRowsLimit = 30;

        /// <summary>Срок хранения дневных логов по умолчанию, дни (0 — не удалять).</summary>
        public const int DefaultLogRetentionDays = 30;

        /// <summary>Синхронизировать часы алкотестера по API по умолчанию.</summary>
        public const bool DefaultSyncDeviceClock = true;

        public SettingsDB(string NameDataBase) : base(NameDataBase)
        {

        }
        public string InnerTable { get; } = "setInner";
        public string AlcoTable { get; } = "setAlco";
        public string AlcoDevicesTable { get; } = "alco_devices";

        string SqlCommand { get; set; } = string.Empty;

        public override string CreateDB()
        {
            // ИЗМЕНЕНО (этап 3): IF NOT EXISTS.
            // ИЗМЕНЕНО (P0.5): SyncMinutes — интервал периодической синхронизации.
            // ИЗМЕНЕНО (P1): DataPath — каталог данных, GridRowsLimit — строк в окне,
            // Autostart — запуск при входе в систему.
            SqlCommand = $"CREATE TABLE IF NOT EXISTS {InnerTable} " +
                         $"(id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, IpInnerage TEXT NOT NULL, " +
                         $"authorization TEXT NOT NULL, key TEXT NOT NULL, BlockHour TEXT NOT NULL, BlockMinute TEXT NOT NULL, " +
                         $"SyncMinutes TEXT NOT NULL DEFAULT '{DefaultSyncMinutes}', " +
                         $"DataPath TEXT NOT NULL DEFAULT '', " +
                         $"GridRowsLimit TEXT NOT NULL DEFAULT '{DefaultGridRowsLimit}', " +
                         $"Autostart TEXT NOT NULL DEFAULT '1', " +
                         $"LogRetentionDays TEXT NOT NULL DEFAULT '{DefaultLogRetentionDays}', " +
                         $"SyncDeviceClock TEXT NOT NULL DEFAULT '1', " +
                         $"AlcoLastRecord TEXT NOT NULL DEFAULT '');";
            Write(SqlCommand);

            SqlCommand = $"CREATE TABLE IF NOT EXISTS {AlcoTable} " +
                         $"(id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, IpAddress TEXT NOT NULL);";
            Write(SqlCommand);

            SqlCommand = $"CREATE TABLE IF NOT EXISTS {AlcoDevicesTable} " +
                         $"(id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, " +
                         $"IpAddress TEXT NOT NULL UNIQUE, Name TEXT, " +
                         $"LastRecord TEXT NOT NULL DEFAULT '', Enabled TEXT NOT NULL DEFAULT '1');";
            Write(SqlCommand);

            // Миграция уже существующих баз: CREATE TABLE IF NOT EXISTS не добавляет колонки.
            MigrateColumns();
            EnsureJournalMode();

            return $"База данных {NameDataBase} создана \n";
        }

        /// <summary>
        /// Добавляет недостающие колонки в setInner у существующих баз.
        /// </summary>
        private void MigrateColumns()
        {
            List<string[]> columns = ReadListArray($"PRAGMA table_info({InnerTable});");
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string[] column in columns)
            {
                if (column.Length > 1)
                    existing.Add(column[1]);
            }

            AddColumnIfMissing(existing, "SyncMinutes", DefaultSyncMinutes.ToString(CultureInfo.InvariantCulture));
            AddColumnIfMissing(existing, "DataPath", string.Empty);
            AddColumnIfMissing(existing, "GridRowsLimit", DefaultGridRowsLimit.ToString(CultureInfo.InvariantCulture));
            AddColumnIfMissing(existing, "Autostart", "1");
            AddColumnIfMissing(existing, "LogRetentionDays", DefaultLogRetentionDays.ToString(CultureInfo.InvariantCulture));
            AddColumnIfMissing(existing, "SyncDeviceClock", "1");
            AddColumnIfMissing(existing, "AlcoLastRecord", string.Empty);
        }

        private void AddColumnIfMissing(HashSet<string> existing, string name, string defaultValue)
        {
            if (existing.Contains(name))
                return;

            Write($"ALTER TABLE {InnerTable} ADD COLUMN {name} TEXT NOT NULL DEFAULT '{defaultValue}';");
            Logger.Info($"settings.db: добавлена колонка {name}");
        }

        private void ValidateTable(string table)
        {
            if (table != InnerTable && table != AlcoTable && table != AlcoDevicesTable)
                throw new ArgumentException($"Unknown table: {table}", nameof(table));
        }

        public void WriteSettingsInner(
            string Table,
            string IpInnerage,
            string Auth,
            string Key,
            string BlockHour,
            string BlockMinute,
            string SyncMinutes = null,
            string DataPath = null,
            string GridRowsLimit = null,
            string Autostart = null,
            string LogRetentionDays = null,
            string SyncDeviceClock = null)
        {
            ValidateTable(Table);
            Write(
                $"INSERT INTO {Table} (IpInnerage, authorization, key, BlockHour, BlockMinute, " +
                $"SyncMinutes, DataPath, GridRowsLimit, Autostart, LogRetentionDays, SyncDeviceClock) " +
                $"VALUES (@ip, @auth, @key, @hour, @minute, @sync, @dataPath, @gridRows, @autostart, @logRetention, @syncClock)",
                ("@ip", IpInnerage.Trim()),
                ("@auth", Auth.Trim()),
                ("@key", Key.Trim()),
                ("@hour", BlockHour),
                ("@minute", BlockMinute),
                ("@sync", NormalizeSyncMinutes(SyncMinutes)),
                ("@dataPath", NormalizeDataPath(DataPath)),
                ("@gridRows", NormalizeGridRowsLimit(GridRowsLimit)),
                ("@autostart", NormalizeAutostart(Autostart)),
                ("@logRetention", NormalizeLogRetentionDays(LogRetentionDays)),
                ("@syncClock", NormalizeSyncDeviceClock(SyncDeviceClock)));
        }

        public void ReWriteSettingsInner(
            string Table,
            string IpInnerage,
            string Auth,
            string Key,
            string BlockHour,
            string BlockMinute,
            string SyncMinutes = null,
            string DataPath = null,
            string GridRowsLimit = null,
            string Autostart = null,
            string LogRetentionDays = null,
            string SyncDeviceClock = null)
        {
            ValidateTable(Table);
            Write(
                $"UPDATE {Table} SET IpInnerage = @ip, authorization = @auth, key = @key, " +
                $"BlockHour = @hour, BlockMinute = @minute, SyncMinutes = @sync, " +
                $"DataPath = @dataPath, GridRowsLimit = @gridRows, Autostart = @autostart, " +
                $"LogRetentionDays = @logRetention, SyncDeviceClock = @syncClock " +
                $"WHERE id = 1",
                ("@ip", IpInnerage),
                ("@auth", Auth),
                ("@key", Key),
                ("@hour", BlockHour),
                ("@minute", BlockMinute),
                ("@sync", NormalizeSyncMinutes(SyncMinutes)),
                ("@dataPath", NormalizeDataPath(DataPath)),
                ("@gridRows", NormalizeGridRowsLimit(GridRowsLimit)),
                ("@autostart", NormalizeAutostart(Autostart)),
                ("@logRetention", NormalizeLogRetentionDays(LogRetentionDays)),
                ("@syncClock", NormalizeSyncDeviceClock(SyncDeviceClock)));
        }

        private static string NormalizeSyncMinutes(string value)
        {
            return string.IsNullOrWhiteSpace(value)
                ? DefaultSyncMinutes.ToString(CultureInfo.InvariantCulture)
                : value.Trim();
        }

        private static string NormalizeDataPath(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();
        }

        private static string NormalizeGridRowsLimit(string value)
        {
            return string.IsNullOrWhiteSpace(value)
                ? DefaultGridRowsLimit.ToString(CultureInfo.InvariantCulture)
                : value.Trim();
        }

        private static string NormalizeAutostart(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? "1" : (value.Trim() == "0" ? "0" : "1");
        }

        private static string NormalizeLogRetentionDays(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return DefaultLogRetentionDays.ToString(CultureInfo.InvariantCulture);

            if (!int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int days))
                return DefaultLogRetentionDays.ToString(CultureInfo.InvariantCulture);

            if (days < 0)
                days = 0;
            if (days > 3650)
                days = 3650;

            return days.ToString(CultureInfo.InvariantCulture);
        }

        private static string NormalizeSyncDeviceClock(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return DefaultSyncDeviceClock ? "1" : "0";

            return value.Trim() == "0" ? "0" : "1";
        }

        /// <summary>
        /// Интервал периодической синхронизации из настроек, минуты.
        /// При отсутствии/некорректном значении возвращает DefaultSyncMinutes.
        /// Значение &lt;= 0 означает «только при старте» (периодическая синхронизация отключена).
        /// </summary>
        public int GetSyncMinutes()
        {
            return GetIntSetting("SyncMinutes", DefaultSyncMinutes);
        }

        /// <summary>Сколько последних замеров показывать в таблице окна.</summary>
        public int GetGridRowsLimit()
        {
            return GetIntSetting("GridRowsLimit", DefaultGridRowsLimit);
        }

        /// <summary>
        /// Устаревшая настройка каталога данных. Используется только для разовой
        /// миграции старых установок в фиксированный каталог.
        /// </summary>
        public string GetDataPath()
        {
            string[] res = Read($"SELECT DataPath FROM {InnerTable} LIMIT 1;");
            return res == null || res[0] == null ? string.Empty : res[0];
        }

        public void ClearDataPath()
        {
            Write($"UPDATE {InnerTable} SET DataPath = '' WHERE id = 1;");
        }

        /// <summary>Автозапуск при входе в систему (по умолчанию включён).</summary>
        public bool GetAutostart()
        {
            return GetIntSetting("Autostart", 1) != 0;
        }

        /// <summary>
        /// Срок хранения дневных логов, дни. 0 — не удалять.
        /// </summary>
        public int GetLogRetentionDays()
        {
            int days = GetIntSetting("LogRetentionDays", DefaultLogRetentionDays);
            if (days < 0) return 0;
            if (days > 3650) return 3650;
            return days;
        }

        /// <summary>Автоматически синхронизировать часы алкотестера по API.</summary>
        public bool GetSyncDeviceClock()
        {
            return GetIntSetting("SyncDeviceClock", DefaultSyncDeviceClock ? 1 : 0) != 0;
        }

        /// <summary>
        /// Последний обработанный адрес памяти алкотестера (чекпоинт опроса).
        /// Пустая строка — чекпоинта ещё нет (первый запуск после обновления).
        /// </summary>
        public string GetAlcoLastRecord()
        {
            string[] res = Read($"SELECT AlcoLastRecord FROM {InnerTable} LIMIT 1;");
            return res == null || res[0] == null ? string.Empty : res[0].Trim();
        }

        public void SetAlcoLastRecord(string value)
        {
            Write($"UPDATE {InnerTable} SET AlcoLastRecord = @value WHERE id = 1;",
                ("@value", value ?? string.Empty));
        }

        /// <summary>
        /// Переносит старую единственную настройку setAlco в alco_devices.
        /// Чекпоинт достаётся первому устройству.
        /// </summary>
        public void EnsureAlcoDevices()
        {
            if (GetCountId(AlcoDevicesTable) > 0)
                return;

            List<string[]> old = ReadListArray($"SELECT IpAddress FROM {AlcoTable} ORDER BY id;");
            if (old.Count == 0)
                return;

            string checkpoint = GetAlcoLastRecord();

            for (int i = 0; i < old.Count; i++)
            {
                string ip = old[i].Length > 0 ? old[i][0] : null;
                if (string.IsNullOrWhiteSpace(ip))
                    continue;

                Write(
                    $"INSERT OR IGNORE INTO {AlcoDevicesTable} " +
                    "(IpAddress, Name, LastRecord, Enabled) VALUES (@ip, NULL, @last, '1');",
                    ("@ip", ip.Trim()),
                    ("@last", i == 0 ? checkpoint : string.Empty));
            }

            Logger.Info($"settings.db: алкотестеры перенесены в {AlcoDevicesTable}");
        }

        /// <summary>Включённые устройства в порядке добавления.</summary>
        public List<AlcoDeviceSetting> GetAlcoDevices()
        {
            var devices = new List<AlcoDeviceSetting>();

            foreach (string[] row in ReadListArray(
                         $"SELECT IpAddress, Name, LastRecord FROM {AlcoDevicesTable} " +
                         "WHERE Enabled <> '0' ORDER BY id;"))
            {
                devices.Add(new AlcoDeviceSetting
                {
                    IpAddress = row.Length > 0 ? row[0] : string.Empty,
                    Name = row.Length > 1 ? row[1] : string.Empty,
                    LastRecord = row.Length > 2 ? row[2] : string.Empty
                });
            }

            return devices;
        }

        /// <summary>
        /// Сохраняет список устройств. Удалённые устройства не удаляются физически,
        /// а помечаются Enabled='0', поэтому их чекпоинт сохраняется для возврата.
        /// </summary>
        public void SaveAlcoDevices(IList<AlcoDeviceSetting> devices)
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string[] row in ReadListArray(
                         $"SELECT IpAddress FROM {AlcoDevicesTable};"))
            {
                if (row.Length > 0)
                    existing.Add(row[0]);
            }

            var requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            ExecuteInTransaction(connection =>
            {
                foreach (AlcoDeviceSetting device in devices)
                {
                    string ip = (device.IpAddress ?? string.Empty).Trim();
                    if (ip.Length == 0)
                        continue;

                    requested.Add(ip);
                    string name = string.IsNullOrWhiteSpace(device.Name) ? null : device.Name.Trim();

                    using (var command = connection.CreateCommand())
                    {
                        if (existing.Contains(ip))
                        {
                            command.CommandText =
                                $"UPDATE {AlcoDevicesTable} SET Name = @name, Enabled = '1' " +
                                "WHERE IpAddress = @ip;";
                        }
                        else
                        {
                            command.CommandText =
                                $"INSERT INTO {AlcoDevicesTable} " +
                                "(IpAddress, Name, LastRecord, Enabled) " +
                                "VALUES (@ip, @name, '', '1');";
                        }

                        command.Parameters.AddWithValue("@ip", ip);
                        command.Parameters.AddWithValue("@name", (object)name ?? DBNull.Value);
                        command.ExecuteNonQuery();
                    }
                }

                foreach (string ip in existing)
                {
                    if (requested.Contains(ip))
                        continue;

                    using (var command = connection.CreateCommand())
                    {
                        command.CommandText =
                            $"UPDATE {AlcoDevicesTable} SET Enabled = '0' WHERE IpAddress = @ip;";
                        command.Parameters.AddWithValue("@ip", ip);
                        command.ExecuteNonQuery();
                    }
                }
            });
        }

        public string GetAlcoDeviceCheckpoint(string ipAddress)
        {
            string[] res = Read(
                $"SELECT LastRecord FROM {AlcoDevicesTable} WHERE IpAddress = @ip LIMIT 1;",
                ("@ip", ipAddress));

            return res == null || res[0] == null ? string.Empty : res[0].Trim();
        }

        public void SetAlcoDeviceCheckpoint(string ipAddress, string value)
        {
            Write(
                $"UPDATE {AlcoDevicesTable} SET LastRecord = @value WHERE IpAddress = @ip;",
                ("@ip", ipAddress),
                ("@value", value ?? string.Empty));
        }

        private int GetIntSetting(string column, int defaultValue)
        {
            string[] res = Read($"SELECT {column} FROM {InnerTable} LIMIT 1;");
            if (res == null || res[0] == null)
                return defaultValue;

            if (!int.TryParse(res[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                return defaultValue;

            return value;
        }

        public int GetCountId(string Table)
        {
            ValidateTable(Table);
            string[] res = Read($"SELECT COUNT(*) FROM {Table};");
            if (res == null || res[0] == null) return 0;
            return int.Parse(res[0]);
        }

        public string[] GetSettingString(string Table)
        {
            ValidateTable(Table);
            if (Table == AlcoTable)
            {
                SqlCommand = $"SELECT IpAddress FROM {Table};";
            }
            else
            {
                SqlCommand = $"SELECT IpInnerage, authorization, key, BlockHour, BlockMinute FROM {Table};";
            }

            return Read(SqlCommand);
        }

        public void WriteSettingsAlco(string Table, string IpAddressAlco)
        {
            ValidateTable(Table);
            Write(
                $"INSERT INTO {Table} (IpAddress) VALUES (@ip)",
                ("@ip", IpAddressAlco));
        }

        public void ReWriteSettingsAlco(string Table, string IpAddressAlco)
        {
            ValidateTable(Table);
            Write(
                $"UPDATE {Table} SET IpAddress = @ip WHERE id = 1",
                ("@ip", IpAddressAlco));
        }
    }
}
