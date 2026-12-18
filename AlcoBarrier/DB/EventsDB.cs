using System;
using System.Collections.Generic;
using System.Globalization;

namespace AlcoBarrier
{
    internal class EventsDB : BaseSQLite
    {
        public EventsDB(string NameDataBase) : base(NameDataBase)
        {

        }

        string SqlCommand { get; set; } = string.Empty;

        public override string CreateDB()
        {
            // ИЗМЕНЕНО (этап 3): IF NOT EXISTS.
            SqlCommand = $"CREATE TABLE IF NOT EXISTS events " +
                $"(id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, iduser TEXT NOT NULL, code TEXT NOT NULL, " +
                $"hex TEXT NOT NULL, cardtamplate TEXT NOT NULL, date TEXT NOT NULL, blockdate TEXT NOT NULL, " +
                $"operation TEXT NOT NULL DEFAULT '{CardActions.Block}', measured_ticks INTEGER NOT NULL DEFAULT 0);";
            Write(SqlCommand);

            MigrateColumns();

            // ДОБАВЛЕНО (этап 3): индекс для быстрого поиска по iduser.
            Write("CREATE INDEX IF NOT EXISTS idx_events_iduser ON events(iduser);");

            // Одна карта — одна ожидающая задача. Повторные сбои блокировки
            // не должны плодить дубли: оставляем самую раннюю задачу.
            Write("DELETE FROM events WHERE id NOT IN " +
                  "(SELECT MIN(id) FROM events GROUP BY hex);");
            Write("CREATE UNIQUE INDEX IF NOT EXISTS ux_events_hex ON events(hex);");

            Write("CREATE TABLE IF NOT EXISTS card_measurement_state " +
                  "(code TEXT NOT NULL COLLATE NOCASE PRIMARY KEY, last_ticks INTEGER NOT NULL);");
            EnsureJournalMode();

            return $"База данных {NameDataBase} создана \n";
        }

        private void MigrateColumns()
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string[] column in ReadListArray("PRAGMA table_info(events);"))
            {
                if (column.Length > 1)
                    existing.Add(column[1]);
            }

            AddColumnIfMissing(existing, "operation",
                $"TEXT NOT NULL DEFAULT '{CardActions.Block}'");
            AddColumnIfMissing(existing, "measured_ticks", "INTEGER NOT NULL DEFAULT 0");
        }

        private void AddColumnIfMissing(HashSet<string> existing, string name, string definition)
        {
            if (existing.Contains(name))
                return;

            Write($"ALTER TABLE events ADD COLUMN {name} {definition};");
            Logger.Info($"events: добавлена колонка {name}");
        }

        public void WriteEvent(string[] Table, DateTime BlockTime)
        {
            DateTime dateTime = DateTime.Now;
            Write(
                "INSERT OR IGNORE INTO events " +
                "(iduser, code, hex, cardtamplate, date, blockdate, operation, measured_ticks) " +
                "VALUES (@iduser, @code, @hex, @cardtamplate, @date, @blockdate, @operation, @ticks)",
                ("@iduser", Table[0]),
                ("@code", Table[1]),
                ("@hex", Table[2]),
                ("@cardtamplate", Table[3]),
                ("@date", dateTime.ToString(CultureInfo.InvariantCulture)),
                ("@blockdate", BlockTime.ToString(CultureInfo.InvariantCulture)),
                ("@operation", CardActions.Block),
                ("@ticks", 0L));
        }

        public List<string[]> ReadEventList()
        {
            SqlCommand = "SELECT id, code, hex, iduser, cardtamplate, date, blockdate, " +
                         "operation, measured_ticks FROM events";
            return ReadListArray(SqlCommand);
        }

        public string[] GetEventById(string id)
        {
            if (!int.TryParse(id, out int parsedId))
                return null;

            return Read(
                "SELECT id, code, hex, iduser, cardtamplate, date, blockdate, " +
                "operation, measured_ticks FROM events WHERE id = @id LIMIT 1;",
                ("@id", parsedId));
        }

        public long GetLastMeasurementTicks(string code)
        {
            if (string.IsNullOrWhiteSpace(code))
                return 0;

            string[] result = Read(
                "SELECT last_ticks FROM card_measurement_state " +
                "WHERE code = @code COLLATE NOCASE LIMIT 1;",
                ("@code", code));

            if (result == null || result.Length == 0)
                return 0;

            return long.TryParse(result[0], NumberStyles.Integer, CultureInfo.InvariantCulture,
                out long ticks)
                ? ticks
                : 0;
        }

        /// <summary>
        /// Фиксирует последний обработанный замер карты и атомарно заменяет
        /// ожидающую задачу: при успехе удаляет старые задачи, при ошибке —
        /// оставляет одну задачу с нужной операцией block/unblock.
        /// </summary>
        public int CommitCardAction(string[] Table, long measuredTicks, string pendingOperation,
            DateTime? blockTime = null)
        {
            if (Table == null)
                throw new ArgumentNullException(nameof(Table));
            if (Table.Length < 4)
                throw new ArgumentException("Ожидается массив [iduser, code, hex, CardTemplate]",
                    nameof(Table));

            DateTime createdAt = DateTime.Now;
            DateTime dueAt = blockTime ?? createdAt;
            int removed = 0;

            ExecuteInTransaction(connection =>
            {
                using (var command = connection.CreateCommand())
                {
                    command.CommandText =
                        "INSERT OR REPLACE INTO card_measurement_state (code, last_ticks) " +
                        "VALUES (@code, @ticks);";
                    command.Parameters.AddWithValue("@code", Table[1] ?? string.Empty);
                    command.Parameters.AddWithValue("@ticks", measuredTicks);
                    command.ExecuteNonQuery();
                }

                using (var command = connection.CreateCommand())
                {
                    command.CommandText =
                        "DELETE FROM events WHERE code = @code COLLATE NOCASE " +
                        "OR hex = @hex COLLATE NOCASE;";
                    command.Parameters.AddWithValue("@code", Table[1] ?? string.Empty);
                    command.Parameters.AddWithValue("@hex", Table[2] ?? string.Empty);
                    removed = command.ExecuteNonQuery();
                }

                if (!string.IsNullOrEmpty(pendingOperation))
                {
                    using (var command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "INSERT INTO events " +
                            "(iduser, code, hex, cardtamplate, date, blockdate, operation, measured_ticks) " +
                            "VALUES (@iduser, @code, @hex, @cardtamplate, @date, @blockdate, " +
                            "@operation, @ticks);";
                        command.Parameters.AddWithValue("@iduser", Table[0] ?? string.Empty);
                        command.Parameters.AddWithValue("@code", Table[1] ?? string.Empty);
                        command.Parameters.AddWithValue("@hex", Table[2] ?? string.Empty);
                        command.Parameters.AddWithValue("@cardtamplate", Table[3] ?? string.Empty);
                        command.Parameters.AddWithValue("@date",
                            createdAt.ToString(CultureInfo.InvariantCulture));
                        command.Parameters.AddWithValue("@blockdate",
                            dueAt.ToString(CultureInfo.InvariantCulture));
                        command.Parameters.AddWithValue("@operation", pendingOperation);
                        command.Parameters.AddWithValue("@ticks", measuredTicks);
                        command.ExecuteNonQuery();
                    }
                }
            });

            return removed;
        }

        public void DeleteString(string id)
        {
            if (!int.TryParse(id, out int parsedId))
            {
                Logger.Warning($"DeleteString: non-numeric id '{id}', skip");
                return;
            }

            Write("DELETE FROM events WHERE id = @id", ("@id", parsedId));
        }
    }
}
