using System;
using System.Text;

namespace AlcoBarrier
{
    /// <summary>
    /// Формирование и разбор HTTP Basic Authorization.
    /// В settings.db хранится готовая строка "Basic &lt;base64(login:password)&gt;".
    /// </summary>
    public static class BasicAuth
    {
        public static string ToBase64(string login, string password)
        {
            byte[] byteArray = Encoding.UTF8.GetBytes($"{login}:{password}");
            return Convert.ToBase64String(byteArray);
        }

        public static string BuildHeader(string login, string password)
        {
            return "Basic " + ToBase64(login, password);
        }

        /// <summary>
        /// Разбирает "Basic ..." (а также старый формат "login:password").
        /// Пароль может содержать двоеточия — делим по первому.
        /// </summary>
        public static bool TryParseHeader(string header, out string login, out string password)
        {
            login = null;
            password = null;

            if (string.IsNullOrWhiteSpace(header))
                return false;

            string value = header.Trim();

            if (value.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            {
                string base64 = value.Substring(6).Trim();
                try
                {
                    string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
                    return TrySplit(decoded, out login, out password);
                }
                catch
                {
                    return false;
                }
            }

            // Совместимость со старым значением, если в базе лежал "login:password".
            return TrySplit(value, out login, out password);
        }

        private static bool TrySplit(string value, out string login, out string password)
        {
            login = null;
            password = null;

            if (string.IsNullOrEmpty(value))
                return false;

            int separator = value.IndexOf(':');
            if (separator < 0)
                return false;

            login = value.Substring(0, separator);
            password = value.Substring(separator + 1);
            return true;
        }
    }
}
