using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    /// <summary>
    /// Сериализует обращения к events.db и выполняет их в пуле потоков.
    /// Раньше семафор и обёртки RunEventsAsync жили в MainForm; область
    /// блокировки сохранена: чтение, добавление, удаление и отмена событий
    /// выполняются по одному.
    /// </summary>
    internal sealed class EventQueue
    {
        private readonly EventsDB _events;
        private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

        internal EventQueue(EventsDB events)
        {
            _events = events ?? throw new ArgumentNullException(nameof(events));
        }

        internal Task AddAsync(string[] data, CancellationToken token)
        {
            return RunAsync(() => _events.WriteEvent(data, DateTime.Now), token);
        }

        internal Task<List<string[]>> ReadAllAsync(CancellationToken token)
        {
            return RunAsync(() => _events.ReadEventList(), token);
        }

        internal Task DeleteAsync(string id, CancellationToken token)
        {
            return RunAsync(() => _events.DeleteString(id), token);
        }

        internal Task<int> RemoveForCardAsync(string[] data, CancellationToken token)
        {
            return RunAsync(() =>
            {
                int removed = 0;
                foreach (string[] row in _events.ReadEventList())
                {
                    if (string.Equals(row[1], data[1], StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(row[2], data[2], StringComparison.OrdinalIgnoreCase))
                    {
                        _events.DeleteString(row[0]);
                        removed++;
                    }
                }

                return removed;
            }, token);
        }

        private async Task RunAsync(Action action, CancellationToken token)
        {
            await _lock.WaitAsync(token);
            try
            {
                await Task.Run(action, token);
            }
            finally
            {
                _lock.Release();
            }
        }

        private async Task<T> RunAsync<T>(Func<T> func, CancellationToken token)
        {
            await _lock.WaitAsync(token);
            try
            {
                return await Task.Run(func, token);
            }
            finally
            {
                _lock.Release();
            }
        }
    }
}
