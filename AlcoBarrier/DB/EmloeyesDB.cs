using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace AlcoBarrier
{
    public class EmloeyesDB : BaseSQLite
    {
        public EmloeyesDB(string NameDataBase) : base(NameDataBase) { }

        public override string CreateDB()
        {
            // ИЗМЕНЕНО (этап 3): IF NOT EXISTS позволяет вызывать метод при каждом старте без ошибок.
            // ИЗМЕНЕНО: поле CardNumberNumeric удалено — оно не сопоставимо с кодом
            // алкотестера. Сопоставление идёт по хвосту hex (CardData из Innerage).
            string SqlCommand = $"CREATE TABLE IF NOT EXISTS employees " +
                $"(idkey INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, " +
                $"name TEXT NOT NULL, " +
                $"iduser TEXT NOT NULL, " +
                $"code TEXT NOT NULL, " +
                $"hex TEXT NOT NULL, " +
                $"id TEXT NOT NULL, " +
                $"CardTemplate TEXT NOT NULL);";
            Write(SqlCommand);

            // ДОБАВЛЕНО (этап 3): индекс для быстрого поиска карты по коду.
            Write("CREATE INDEX IF NOT EXISTS idx_employees_code ON employees(code);");
            EnsureJournalMode();

            return $"База данных {NameDataBase} создана \n";
        }

        // ДОБАВЛЕНО (этап 3): атомарная замена всей таблицы сотрудников.
        // ИЗМЕНЕНО (пункт 1): защита от обнуления — null или пустой список не трогает таблицу.
        // DROP TABLE в этом методе выполняется безвозвратно, поэтому пустой набор данных
        // (сбой сети, пустой ответ Innerage) не должен приводить к потере базы.
        // ИЗМЕНЕНО (рефакторинг XmlHandler): на вход приходят типизированные карты,
        // а не позиционный string[6] — перепутать колонки больше нельзя.
        public void ReplaceAll(IReadOnlyList<EmployeeCard> cards)
        {
            if (cards == null || cards.Count == 0)
            {
                Logger.Warning("ReplaceAll: пустой список карт, таблица employees не изменена");
                return;
            }

            ExecuteInTransaction((connection) =>
            {
                using (var cmd = connection.CreateCommand())
                {
                    // 1. Удаляем старую таблицу
                    cmd.CommandText = "DROP TABLE IF EXISTS employees;";
                    cmd.ExecuteNonQuery();

                    // 2. Создаем новую (без CardNumberNumeric)
                    cmd.CommandText = $"CREATE TABLE employees " +
                        $"(idkey INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, " +
                        $"name TEXT NOT NULL, iduser TEXT NOT NULL, code TEXT NOT NULL, " +
                        $"hex TEXT NOT NULL, id TEXT NOT NULL, CardTemplate TEXT NOT NULL);";
                    cmd.ExecuteNonQuery();

                    // 3. Создаем индекс
                    cmd.CommandText = "CREATE INDEX idx_employees_code ON employees(code);";
                    cmd.ExecuteNonQuery();

                    // 4. Вставляем данные пачкой
                    cmd.CommandText = "INSERT INTO employees (name, iduser, code, hex, id, CardTemplate) " +
                                      "VALUES (@name, @iduser, @code, @hex, @id, @cardTemplate)";

                    var pName = cmd.Parameters.Add("@name", SqliteType.Text);
                    var pIdUser = cmd.Parameters.Add("@iduser", SqliteType.Text);
                    var pCode = cmd.Parameters.Add("@code", SqliteType.Text);
                    var pHex = cmd.Parameters.Add("@hex", SqliteType.Text);
                    var pId = cmd.Parameters.Add("@id", SqliteType.Text);
                    var pCardTemplate = cmd.Parameters.Add("@cardTemplate", SqliteType.Text);

                    foreach (EmployeeCard card in cards)
                    {
                        pName.Value = card.UserName ?? string.Empty;
                        pIdUser.Value = card.UserAddress ?? string.Empty;
                        pCode.Value = card.CardNumber ?? string.Empty;
                        pHex.Value = card.CardData ?? string.Empty;
                        pId.Value = card.CardId ?? string.Empty;
                        pCardTemplate.Value = card.CardTemplate ?? string.Empty;

                        cmd.ExecuteNonQuery();
                    }
                }
            });
        }

        /// <summary>
        /// Ищет сотрудника по коду, который прислал алкотестер.
        /// ИЗМЕНЕНО: код — десятичное число (например, 40452), а в Innerage карта
        /// хранится как CardData/hex (например, 1A0000000000000000159E04).
        /// Сопоставление идёт по последним 4 hex-цифрам hex: 40452 = 0x9E04.
        /// Если подходящих карт несколько — возвращает null и пишет WARNING.
        /// </summary>
        public string GetNameCard(string code)
        {
            string[] row = FindCardRow(code, true);
            return row?[4];
        }

        /// <summary>
        /// Параметры карты для блокировки: [iduser, code, hex, CardTemplate].
        /// ИЗМЕНЕНО: поиск по хвосту hex (см. GetNameCard), CardNumberNumeric удалён.
        /// При неоднозначном совпадении возвращает null; вызывающая сторона
        /// откладывает операцию до появления однозначного сопоставления.
        /// </summary>
        public string[] GetUserParam(string code, bool logAmbiguity = true)
        {
            string[] row = FindCardRow(code, logAmbiguity);
            if (row == null)
                return null;

            return new[] { row[0], row[1], row[2], row[3] };
        }

        private string[] FindCardRow(string code, bool logAmbiguity)
        {
            string suffix = ToHexSuffix(code);

            if (suffix != null)
            {
                List<string[]> byHex = ReadListArray(
                    "SELECT iduser, code, hex, CardTemplate, name FROM employees " +
                    "WHERE hex LIKE '%' || @suffix",
                    ("@suffix", suffix));

                if (byHex.Count > 0)
                    return ResolveAmbiguity(byHex, code, logAmbiguity);
            }

            List<string[]> exact = ReadListArray(
                "SELECT iduser, code, hex, CardTemplate, name FROM employees WHERE code = @code",
                ("@code", code));

            return ResolveAmbiguity(exact, code, logAmbiguity);
        }

        private static string[] ResolveAmbiguity(List<string[]> rows, string code,
            bool logAmbiguity)
        {
            if (rows == null || rows.Count == 0)
                return null;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hexes = new List<string>();

            foreach (string[] row in rows)
            {
                string key = row[0] + "|" + row[1] + "|" + row[2];
                if (seen.Add(key))
                    hexes.Add(row[2]);
            }

            if (seen.Count == 1)
                return rows[0];

            if (logAmbiguity)
            {
                Logger.Warning($"Карта {code} неоднозначна: подходят {seen.Count} карт " +
                               $"({string.Join(", ", hexes)}); действие по карте не выполнено");
            }

            return null;
        }

        /// <summary>
        /// Десятичный код алкотестера → hex-хвост CardData: 40452 → "9E04".
        /// Для кодов больше 16 бит возвращается более длинный hex (4562436 → "459E04");
        /// в списке кандидатов уже есть младшие 16 бит, поэтому совпадение находится.
        /// </summary>
        private static string ToHexSuffix(string code)
        {
            if (string.IsNullOrWhiteSpace(code))
                return null;

            if (!ulong.TryParse(code, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong value))
                return null;

            return value.ToString("X4", CultureInfo.InvariantCulture);
        }

        // ИЗМЕНЕНО (пункт 7): удалён WriteRow(string[] emp) — позиционный массив
        // на 6 элементов, в который легко передать несовместимый набор (например,
        // 4 элемента из GetUserParam) и испортить строку. В приложении employees
        // наполняется только через ReplaceAll.
        //
        // ИЗМЕНЕНО (пункт 7): удалён DeleteTable() — не использовался;
        // полная замена таблицы уже есть в ReplaceAll (в одной транзакции).
    }
}
