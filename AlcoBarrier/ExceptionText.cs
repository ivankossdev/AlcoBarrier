using System;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AlcoBarrier
{
    /// <summary>
    /// Короткое однострочное описание исключения с цепочкой InnerException.
    /// Нужно для логов: внешний HttpRequestException несёт только общий текст
    /// («Произошла ошибка при отправке запроса.»), а первопричина
    /// (WebException/SocketException: отказ, таймаут, нет маршрута) находится
    /// во вложенных исключениях.
    /// </summary>
    internal static class ExceptionText
    {
        public static string Describe(Exception ex)
        {
            if (ex == null)
                return string.Empty;

            var builder = new StringBuilder();
            Append(builder, ex);
            return builder.ToString();
        }

        private static void Append(StringBuilder builder, Exception ex)
        {
            if (ex == null)
                return;

            if (builder.Length > 0)
                builder.Append(" -> ");

            builder.Append(ex.GetType().Name).Append(": ").Append(OneLine(ex.Message));

            string extra = GetExtra(ex);
            if (!string.IsNullOrEmpty(extra))
                builder.Append(" (").Append(extra).Append(')');

            if (ex is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                    Append(builder, inner);
                return;
            }

            Append(builder, ex.InnerException);
        }

        private static string GetExtra(Exception ex)
        {
            if (ex is WebException web)
                return $"Status={web.Status}";

            if (ex is SocketException socket)
                return $"SocketError={socket.SocketErrorCode}, код {socket.ErrorCode}";

            return null;
        }

        private static string OneLine(string message)
        {
            if (string.IsNullOrEmpty(message))
                return string.Empty;

            return message.Replace("\r", " ").Replace("\n", " ").Trim();
        }
    }
}
