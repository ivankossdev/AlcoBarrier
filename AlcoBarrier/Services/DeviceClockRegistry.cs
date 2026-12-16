using System;
using System.Collections.Concurrent;

namespace AlcoBarrier
{
    /// <summary>
    /// Последнее известное смещение часов алкотестера относительно часов ПК.
    /// Смещение вычисляется при синхронизации и используется для приведения
    /// времени замера к единой шкале ПК. Пока смещение для устройства неизвестно,
    /// порядок операций определяется временем получения записи.
    /// </summary>
    internal sealed class DeviceClockRegistry
    {
        private readonly ConcurrentDictionary<string, TimeSpan> _offsets =
            new ConcurrentDictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);

        internal void SetOffset(string ipAddress, TimeSpan offset)
        {
            if (string.IsNullOrWhiteSpace(ipAddress))
                return;

            _offsets[ipAddress.Trim()] = offset;
        }

        internal bool TryGetOffset(string ipAddress, out TimeSpan offset)
        {
            offset = TimeSpan.Zero;
            if (string.IsNullOrWhiteSpace(ipAddress))
                return false;

            return _offsets.TryGetValue(ipAddress.Trim(), out offset);
        }
    }
}
