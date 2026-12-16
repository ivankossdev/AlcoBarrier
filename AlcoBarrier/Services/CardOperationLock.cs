using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    /// <summary>
    /// Сериализует операции по одной карте между обработкой замеров и
    /// планировщиком повторов. Разные карты не блокируют друг друга.
    /// </summary>
    internal sealed class CardOperationLock
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks =
            new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

        internal async Task<IDisposable> AcquireAsync(string cardKey, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(cardKey))
                throw new ArgumentException("Ключ карты не задан", nameof(cardKey));

            SemaphoreSlim semaphore = _locks.GetOrAdd(cardKey, _ => new SemaphoreSlim(1, 1));
            await semaphore.WaitAsync(token).ConfigureAwait(false);
            return new Lease(semaphore);
        }

        private sealed class Lease : IDisposable
        {
            private SemaphoreSlim _semaphore;

            internal Lease(SemaphoreSlim semaphore)
            {
                _semaphore = semaphore;
            }

            public void Dispose()
            {
                SemaphoreSlim semaphore = Interlocked.Exchange(ref _semaphore, null);
                semaphore?.Release();
            }
        }
    }
}
