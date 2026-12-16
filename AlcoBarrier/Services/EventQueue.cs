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

        internal Task<List<string[]>> ReadAllAsync(CancellationToken token)
        {
            return RunAsync(() => _events.ReadEventList(), token);
        }

        internal Task DeleteAsync(string id, CancellationToken token)
        {
            return RunAsync(() => _events.DeleteString(id), token);
        }

        internal Task<string[]> GetEventAsync(string id, CancellationToken token)
        {
            return RunAsync(() => _events.GetEventById(id), token);
        }

        internal Task<long> GetLastMeasurementTicksAsync(string code, CancellationToken token)
        {
            return RunAsync(() => _events.GetLastMeasurementTicks(code), token);
        }

        internal Task<int> CommitCardActionAsync(string[] data, long measuredTicks,
            string pendingOperation, CancellationToken token)
        {
            return RunAsync(
                () => _events.CommitCardAction(data, measuredTicks, pendingOperation),
                token);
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
