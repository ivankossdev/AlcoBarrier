using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;

namespace AlcoBarrier
{
    public class MyJson
    {
        public string CmdTypeHeader(string command)
        {
            try
            {
                var forecastObject = new JsonObject
                {
                    ["cmdType"] = command
                };
                return forecastObject.ToJsonString();
            }
            catch (Exception ex)
            {
                // ИЗМЕНЕНО (P2): Console.WriteLine в WinExe не виден — пишем в лог.
                Logger.Error($"MyJson.CmdTypeHeader({command}): не удалось собрать JSON-команду", ex);
            }
            return "Not Result";
        }

        /// <summary>
        /// Адрес последней записи в памяти устройства.
        /// ИЗМЕНЕНО (P2): наружу отдаётся причина ошибки, чтобы вызывающий код мог
        /// отличить «нет связи» от «устройство вернуло некорректный ответ».
        /// Логирование здесь не выполняется: метод вызывается на каждом опросе (250 мс),
        /// сообщение пишет вызывающий — один раз на серию ошибок.
        /// </summary>
        public string GetCountMessage(string jsonString, out string error)
        {
            error = null;
            string Result = string.Empty;
            try
            {
                JsonNode jsonNode = JsonNode.Parse(jsonString);
                Result = jsonNode["LastRecord"]["MemAddr"].ToString();
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
            }
            return Result;
        }

        private readonly EmloeyesDB employee;

        /// <summary>
        /// ИЗМЕНЕНО (P1/P2.4): путь к employees.db передаётся явно — база лежит
        /// в каталоге данных, а не в текущем рабочем каталоге процесса.
        /// </summary>
        public MyJson(string employeesDataPath)
        {
            employee = new EmloeyesDB("employees") { Path = employeesDataPath };
        }

        /// <summary>
        /// Разбирает запись алкотестера.
        /// ИЗМЕНЕНО (P1): aboveThreshold = true только для кода 5 («результат выше порога»);
        /// блокировка карты выполняется только для таких замеров, код 4 — просто в журнал.
        /// </summary>
        /// <summary>MemAddr записи getLog — стабильный ключ идемпотентности loguser.</summary>
        public static string GetMemAddr(string jsonString)
        {
            try
            {
                JsonNode node = JsonNode.Parse(jsonString);
                return node?["Records"]?[0]?["MemAddr"]?.ToString();
            }
            catch
            {
                return null;
            }
        }

        public string[] GetArrayResult(string jsonString, out bool aboveThreshold)
        {
            aboveThreshold = false;
            string[] Message = new string[6];

            JsonNode jsonNode;
            try
            {
                jsonNode = JsonNode.Parse(jsonString);
                if (jsonNode == null) return Message;

                if (jsonNode["getLog"] == null)
                {
                    var records = jsonNode["Records"]?.AsArray();
                    if (records == null || records.Count == 0) return Message;

                    var record = records[0];

                    string Code = record["Code"]?.ToString();
                    if (Code == "4" || Code == "5")
                    {
                        aboveThreshold = Code == "5";
                        Message[0] = record["Date"]?.ToString();
                        Message[1] = record["Time"]?.ToString();
                        Message[2] = $"{record["Result"]} мг/л";

                        // ИЗМЕНЕНО (пункт 4): не угадываем формат кода карты, а проверяем
                        // несколько кандидатов в employees. Раньше номер карты жёстко
                        // брался как WiegandLSB & 0xFFFF, поэтому при 32-битном коде,
                        // битах чётности (настройка Н2.19) или отсутствии карты получался
                        // «0», и все замеры выглядели как Unknown card: 0.
                        if (TryResolveEmployee(record, out string cardNumber, out string employeeName,
                                out string cardIdentity))
                        {
                            Message[4] = cardNumber;
                            Message[3] = employeeName;
                            // Устойчивый идентификатор карты — полный Wiegand-код.
                            // Message[4] остаётся номером, который показывается в UI/loguser
                            // и может меняться в зависимости от того, какой кандидат нашёлся.
                            Message[5] = cardIdentity;

                            if (employeeName == null)
                            {
                                // ДОБАВЛЕНО: в лог попадают все проверенные варианты и
                                // разбор Wiegand-кода — так видно, какой хвост hex искать.
                                List<string> candidates = GetCardCodeCandidates(record);
                                Logger.Warning($"Wiegand LSB={record["WiegandLSB"]}, MSB={record["WiegandMSB"]}" +
                                               $"{DescribeWiegand(record)}: сотрудник не найден; " +
                                               $"проверены коды: {string.Join(", ", candidates)}");
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // ИЗМЕНЕНО (P2): вместо Console.WriteLine — лог с контекстом.
                // Если это строка "Message :..." от RequestAlcoReader, то сбой уже
                // залогирован как транспортная ошибка — не дублируем.
                if (!IsTransportError(jsonString))
                {
                    Logger.Warning($"MyJson.GetArrayResult: не удалось разобрать запись устройства " +
                                   $"(длина ответа {jsonString?.Length ?? 0}): {ex.Message}");
                }
            }

            return Message;
        }

        /// <summary>
        /// Разбирает любую запись устройства, включая служебные события (9/10/6 и т.п.).
        /// Возвращает null, если ответ не JSON или не содержит Records/Code.
        /// ДОБАВЛЕНО (P2.4): события 9 («Информация о карте доступа») и 10 («Выход из
        /// измерения из-за прерванного выдоха») не являются замерами, но могут нести
        /// код карты — они пишутся только в лог.
        /// </summary>
        public DeviceEvent GetDeviceEvent(string jsonString)
        {
            try
            {
                JsonNode jsonNode = JsonNode.Parse(jsonString);
                var records = jsonNode?["Records"]?.AsArray();
                if (records == null || records.Count == 0)
                    return null;

                var record = records[0];
                string code = record["Code"]?.ToString();
                if (string.IsNullOrEmpty(code))
                    return null;

                var deviceEvent = new DeviceEvent
                {
                    Code = code,
                    Date = record["Date"]?.ToString(),
                    Time = record["Time"]?.ToString(),
                    Description = record["DescrRU"]?.ToString()
                };

                if (TryResolveEmployee(record, out string cardNumber, out string employeeName,
                        out _))
                {
                    deviceEvent.CardNumber = cardNumber;
                    deviceEvent.EmployeeName = employeeName;
                }

                return deviceEvent;
            }
            catch (Exception ex)
            {
                // Транспортные ошибки уже залогированы в RequestAlcoReader.
                if (!IsTransportError(jsonString))
                    Logger.Warning($"MyJson.GetDeviceEvent: не удалось разобрать событие устройства: {ex.Message}");

                return null;
            }
        }

        /// <summary>
        /// Определяет код карты и сотрудника по Wiegand-полям записи.
        /// Возвращает false, если карта в записи отсутствует.
        /// </summary>
        private bool TryResolveEmployee(JsonNode record, out string cardNumber,
            out string employeeName, out string cardIdentity)
        {
            cardNumber = null;
            employeeName = null;
            cardIdentity = null;

            List<string> candidates = GetCardCodeCandidates(record);
            if (candidates.Count == 0)
                return false;

            cardIdentity = candidates[0];
            cardNumber = cardIdentity;

            foreach (string candidate in candidates)
            {
                string name = employee.GetNameCard(candidate);
                if (name != null)
                {
                    cardNumber = candidate;
                    employeeName = name;
                    break;
                }
            }

            return true;
        }

        public string GetInfoAlcoBarrier(string jsonString)
        {
            JsonNode jsonNode;
            string Result = string.Empty;
            try
            {
                jsonNode = JsonNode.Parse(jsonString);
                if (jsonNode["EthBlock"] != null)
                {
                    Result = $"AlcoBarrier Host: {jsonNode["EthBlock"]["HostName"]}";
                }
            }
            catch (Exception ex)
            {
                // ИЗМЕНЕНО (P2): Console.WriteLine заменён на лог; транспортные ошибки
                // ("Message :...") не логируем повторно.
                if (!IsTransportError(jsonString))
                    Logger.Warning($"MyJson.GetInfoAlcoBarrier: некорректный ответ устройства: {ex.Message}");
            }

            return Result;
        }

        /// <summary>
        /// Пояснение к Wiegand-коду для лога: при исключённых битах чётности
        /// (настройка блока сопряжения [2.19] = «Да») 24-битный код состоит из
        /// 8-битного facility и 16-битного номера карты.
        /// </summary>
        private static string DescribeWiegand(JsonNode record)
        {
            if (!TryParseWiegandCode(record["WiegandLSB"]?.ToString(), out ulong lsb))
                return string.Empty;

            ulong msb = 0;
            TryParseWiegandCode(record["WiegandMSB"]?.ToString(), out msb);

            ulong code = lsb | (msb << 32);
            if (code == 0)
                return string.Empty;

            if (code <= 0xFFFFFF)
                return $" (24 бита: facility={(code >> 16) & 0xFF}, card={code & 0xFFFF})";

            if (code <= 0x3FFFFFF)
                return $" (26 бит с чётностью: facility={(code >> 17) & 0xFF}, card={(code >> 1) & 0xFFFF})";

            return $" (полный код {code})";
        }

        /// <summary>Ответ AlcoReader, сформированный при ошибке транспорта, а не JSON от устройства.</summary>
        private static bool IsTransportError(string text)
        {
            return text != null && text.StartsWith("Message :", StringComparison.Ordinal);
        }

        /// <summary>
        /// Возможные номера карты из Wiegand-кода события.
        /// По протоколу (таблица 12): WiegandLSB — младшие 32 бита кода, WiegandMSB — старшие 32 бита.
        /// Пустой список означает, что устройство не передало код карты.
        /// </summary>
        private static List<string> GetCardCodeCandidates(JsonNode record)
        {
            if (!TryParseWiegandCode(record["WiegandLSB"]?.ToString(), out ulong lsb))
                return new List<string>();

            ulong msb = 0;
            TryParseWiegandCode(record["WiegandMSB"]?.ToString(), out msb);

            return GetCardCodeCandidates(lsb | (msb << 32));
        }

        /// <summary>
        /// Кандидаты номера карты по полному Wiegand-коду. Используется также при
        /// повторном сопоставлении отложенной операции, когда карта появилась в
        /// employees позже замера.
        /// </summary>
        internal static List<string> GetCardCodeCandidates(ulong code)
        {
            List<string> candidates = new List<string>();
            if (code == 0)
                return candidates;

            // Сначала полный код: если СКУД хранит полный идентификатор карты
            // (например, 020808A5 против 014508A5), он снимает неоднозначность
            // одинаковых младших 16 бит.
            AddCandidate(candidates, code);

            // Если биты чётности остались в коде (Н2.19 = «Нет»), номер карты сдвинут на один бит.
            AddCandidate(candidates, (ushort)((code >> 1) & 0xFFFF));

            // Wiegand-26/34 без бит чётности (Н2.19 = «Да»): номер карты — младшие 16 бит.
            AddCandidate(candidates, (ushort)(code & 0xFFFF));

            return candidates;
        }

        private static void AddCandidate(List<string> candidates, ulong value)
        {
            if (value == 0)
                return;

            string text = value.ToString(CultureInfo.InvariantCulture);
            if (!candidates.Contains(text))
                candidates.Add(text);
        }

        private static bool TryParseWiegandCode(string text, out ulong value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            text = text.Trim();

            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return ulong.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);

            if (ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
                return true;

            // Страховка: код мог прийти знаковым 32-битным числом.
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long signedValue))
            {
                value = unchecked((ulong)signedValue);
                return true;
            }

            // Страховка: код может прийти hex-строкой без префикса.
            return ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }
    }
}