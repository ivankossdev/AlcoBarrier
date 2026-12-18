using System;

namespace AlcoBarrier
{
    /// <summary>
    /// Чекпоинт одного устройства (последний обработанный адрес памяти).
    /// Начальное значение читается из settings.db один раз при загрузке списка
    /// устройств, а в горячем цикле опроса используется это значение в памяти.
    /// В БД чекпоинт записывается только при реальном изменении.
    /// </summary>
    internal sealed class DeviceCheckpoint
    {
        private readonly string _ipAddress;
        private readonly Action<string, string> _persist;
        private readonly object _sync = new object();
        private string _value;

        public DeviceCheckpoint(string ipAddress, string initialValue,
            Action<string, string> persist)
        {
            _ipAddress = ipAddress ?? throw new ArgumentNullException(nameof(ipAddress));
            _persist = persist ?? throw new ArgumentNullException(nameof(persist));
            _value = (initialValue ?? string.Empty).Trim();
        }

        /// <summary>Текущее значение чекпоинта в памяти.</summary>
        public string Value
        {
            get
            {
                lock (_sync)
                    return _value;
            }
        }

        /// <summary>
        /// Сохраняет новое значение. Если оно совпадает с текущим, обращения к
        /// хранилищу нет. Сначала выполняется запись в БД и только после успеха
        /// обновляется значение в памяти, чтобы при сбое БД чекпоинт не «уехал» вперёд.
        /// </summary>
        /// <returns>true, если значение изменилось и было сохранено.</returns>
        public bool SaveIfChanged(string value)
        {
            string normalized = (value ?? string.Empty).Trim();
            lock (_sync)
            {
                if (string.Equals(_value, normalized, StringComparison.Ordinal))
                    return false;

                _persist(_ipAddress, normalized);
                _value = normalized;
                return true;
            }
        }
    }
}
