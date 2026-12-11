using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;

namespace AlcoBarrier
{
    /// <summary>Одна запись памяти алкотестера (getLog).</summary>
    public sealed class AlcoMemoryRecord
    {
        public string MemAddr { get; set; }
        public string Date { get; set; }
        public string Time { get; set; }
        public string Code { get; set; }
        public string Description { get; set; }
        public string Result { get; set; }
        public string Unit { get; set; }
        public string WiegandLsb { get; set; }
        public string WiegandMsb { get; set; }
    }

    /// <summary>
    /// Чтение всей памяти событий алкотестера пакетами.
    /// </summary>
    public static class AlcoMemory
    {
        public const int BatchSize = 200;

        public static string BuildGetLogInfCommand()
        {
            return "{\"cmdType\":\"getLogInf\"}";
        }

        public static string BuildGetLogCommand(ulong address, int quantity)
        {
            return $"{{\"cmdType\":\"getLog\",\"Position\":\"fromAddr\"," +
                   $"\"MemAddr\":{address.ToString(CultureInfo.InvariantCulture)}," +
                   $"\"QTY\":{quantity.ToString(CultureInfo.InvariantCulture)}}}";
        }

        public static bool TryParseLogInfo(string json, out ulong first, out ulong last,
            out int quantity, out string error)
        {
            first = 0;
            last = 0;
            quantity = 0;
            error = null;

            try
            {
                JsonNode node = JsonNode.Parse(json);
                if (node == null)
                {
                    error = "пустой ответ getLogInf";
                    return false;
                }

                if (!ulong.TryParse(node["FirstRecord"]?["MemAddr"]?.ToString(),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out first) ||
                    !ulong.TryParse(node["LastRecord"]?["MemAddr"]?.ToString(),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out last))
                {
                    error = "в ответе getLogInf нет адресов записей";
                    return false;
                }

                int.TryParse(node["QTY"]?.ToString(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out quantity);
                return last >= first;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static List<AlcoMemoryRecord> ParseRecords(string json)
        {
            var result = new List<AlcoMemoryRecord>();

            try
            {
                JsonNode node = JsonNode.Parse(json);
                if (!(node?["Records"] is JsonArray records))
                    return result;

                foreach (JsonNode item in records)
                {
                    if (item == null)
                        continue;

                    result.Add(new AlcoMemoryRecord
                    {
                        MemAddr = item["MemAddr"]?.ToString(),
                        Date = item["Date"]?.ToString(),
                        Time = item["Time"]?.ToString(),
                        Code = item["Code"]?.ToString(),
                        Description = item["DescrRU"]?.ToString(),
                        Result = item["Result"]?.ToString(),
                        Unit = item["UnitRU"]?.ToString(),
                        WiegandLsb = item["WiegandLSB"]?.ToString(),
                        WiegandMsb = item["WiegandMSB"]?.ToString()
                    });
                }
            }
            catch
            {
                // Некорректный ответ — возвращаем то, что успели разобрать.
            }

            return result;
        }
    }
}
