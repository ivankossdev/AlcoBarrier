using System;

namespace AlcoBarrier
{
    internal static class CardActions
    {
        internal const string Block = "block";
        internal const string Unblock = "unblock";

        private const string PendingHexPrefix = "pending:";

        /// <summary>
        /// Синтетический ключ события для карты, которую пока не удалось сопоставить
        /// с сотрудником. Реальный hex неизвестен; при появлении карты в employees
        /// операция будет повторно сопоставлена по стабильному идентификатору карты.
        /// </summary>
        internal static string PendingHex(string cardIdentity)
        {
            return PendingHexPrefix + (cardIdentity ?? string.Empty);
        }

        internal static bool IsPendingHex(string hex)
        {
            return hex != null &&
                   hex.StartsWith(PendingHexPrefix, StringComparison.Ordinal);
        }
    }
}
