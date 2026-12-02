using System;
using System.Globalization;
using System.Text.Json.Nodes;

namespace AlcoBarrier
{
    /// <summary>
    /// Синхронизация часов алкотестера через API getTime/setTime
    /// (протокол, таблицы 17–18). Устройство не имеет доступного меню времени,
    /// поэтому коррекция выполняется программно.
    /// </summary>
    public static class AlcoClockSync
    {
        /// <summary>Порог, после которого время устройства перезаписывается.</summary>
        public const int DriftThresholdSeconds = 60;

        public static string BuildGetTimeCommand()
        {
            return "{\"cmdType\":\"getTime\"}";
        }

        public static string BuildGetStatCommand()
        {
            return "{\"cmdType\":\"getStat\"}";
        }

        public static string BuildSetTimeCommand(DateTime time)
        {
            // На практике setTime ожидает отдельные поля Hours/Minutes/Seconds:
            // строка Time="HH-MM" меняет только часы, а минуты игнорирует.
            // Секунды устройство принимает, поэтому ставим точное время.
            return $"{{\"cmdType\":\"setTime\",\"Date\":\"{time:yyyy-MM-dd}\"," +
                   $"\"Hours\":{time.Hour.ToString(CultureInfo.InvariantCulture)}," +
                   $"\"Minutes\":{time.Minute.ToString(CultureInfo.InvariantCulture)}," +
                   $"\"Seconds\":{time.Second.ToString(CultureInfo.InvariantCulture)}}}";
        }

        /// <summary>
        /// Разбирает ответ getTime. Секунды в setTime не передаются, но getTime их отдаёт.
        /// </summary>
        public static bool TryParseDeviceTime(string json, out DateTime deviceTime, out string error)
        {
            deviceTime = default;
            error = null;

            if (string.IsNullOrWhiteSpace(json))
            {
                error = "пустой ответ getTime";
                return false;
            }

            try
            {
                JsonNode node = JsonNode.Parse(json);
                if (node == null)
                {
                    error = "пустой JSON getTime";
                    return false;
                }

                int year = ReadInt(node, "Year");
                int month = ReadInt(node, "Month");
                int day = ReadInt(node, "Day");
                int hour = ReadInt(node, "Hours");
                int minute = ReadInt(node, "Minutes");
                int second = ReadInt(node, "Seconds");

                if (year > 0 && month > 0 && day > 0)
                {
                    deviceTime = new DateTime(year, month, day,
                        Math.Min(hour, 23), Math.Min(minute, 59), Math.Min(second, 59));
                    return true;
                }

                string date = node["Date"]?.ToString();
                string time = node["Time"]?.ToString();

                if (DateTime.TryParseExact($"{date} {time?.Replace(':', '-')}",
                        new[] { "yyyy-MM-dd HH-mm", "yyyy-MM-dd HH-mm-ss" },
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out deviceTime))
                {
                    return true;
                }

                error = $"не удалось разобрать дату/время устройства: Date='{date}', Time='{time}'";
                return false;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        public static bool IsDriftSignificant(DateTime deviceTime, DateTime pcTime, out TimeSpan drift)
        {
            drift = deviceTime - pcTime;
            return Math.Abs(drift.TotalSeconds) > DriftThresholdSeconds;
        }

        /// <summary>Устройство в режиме ожидания (AnalyzerStat.Code = 4).</summary>
        public static bool IsDeviceIdle(string getStatJson)
        {
            try
            {
                JsonNode node = JsonNode.Parse(getStatJson);
                string code = node?["AnalyzerStat"]?["Code"]?.ToString();
                return code == "4";
            }
            catch
            {
                return false;
            }
        }

        public static bool IsSetTimeSuccess(string json)
        {
            try
            {
                JsonNode node = JsonNode.Parse(json);
                string result = node?["Result"]?.ToString();
                return string.Equals(result, "Ok", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static string FormatDrift(TimeSpan drift)
        {
            string sign = drift.TotalSeconds >= 0 ? "+" : "-";
            TimeSpan absolute = drift.Duration();
            return $"{sign}{(int)absolute.TotalMinutes} мин {absolute.Seconds} с";
        }

        private static int ReadInt(JsonNode node, string name)
        {
            return int.TryParse(node?[name]?.ToString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int value)
                ? value
                : 0;
        }
    }
}
