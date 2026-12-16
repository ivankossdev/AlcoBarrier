using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    /// <summary>
    /// Периодически повторяет отложенные блокировки карт из events.db.
    /// Логика timer1_Tick перенесена из MainForm без изменения интервалов,
    /// backoff, порядка удаления событий и сообщений в лог.
    /// </summary>
    internal sealed class BlockRetryScheduler : IDisposable
    {
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

        private readonly EmloeyesDB _employeesDb;
        private readonly IInnerageClient _innerageClient;
        private readonly EventQueue _eventQueue;
        private readonly Timer _timer;
        private readonly Dictionary<string, BlockRetryState> _retries =
            new Dictionary<string, BlockRetryState>();

        private int _busy;
        private CancellationToken _token;

        internal BlockRetryScheduler(EmloeyesDB employeesDb, IInnerageClient innerageClient,
            EventQueue eventQueue)
        {
            _employeesDb = employeesDb ?? throw new ArgumentNullException(nameof(employeesDb));
            _innerageClient = innerageClient ?? throw new ArgumentNullException(nameof(innerageClient));
            _eventQueue = eventQueue ?? throw new ArgumentNullException(nameof(eventQueue));
            _timer = new Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
        }

        internal void Start(CancellationToken token)
        {
            _token = token;
            int intervalMs = (int)Interval.TotalMilliseconds;
            _timer.Change(intervalMs, intervalMs);
        }

        private async void OnTimer(object state)
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
                return;

            try
            {
                await ProcessDueEventsAsync(_token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Logger.Error("timer1_Tick error", ex);
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        }

        /// <summary>Один проход обработки очереди. Используется таймером и тестами.</summary>
        internal async Task ProcessDueEventsAsync(CancellationToken token)
        {
            DateTime now = DateTime.Now;
            HashSet<string> aliveIds = new HashSet<string>(StringComparer.Ordinal);

            // ИЗМЕНЕНО (пункт 5): чтение списка событий — в пуле потоков.
            List<string[]> scheduledEvents = await _eventQueue.ReadAllAsync(token);

            foreach (string[] s in scheduledEvents)
            {
                if (token.IsCancellationRequested) return;

                aliveIds.Add(s[0]);

                // ИЗМЕНЕНО (P1): битая blockdate больше не обрывает весь проход таймера.
                // Такая запись нерабочая: фиксируем в логе и удаляем, остальные события
                // продолжают обрабатываться.
                if (!DateTime.TryParse(s[6], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime blockTime))
                {
                    Logger.Error($"events: некорректная blockdate '{s[6]}' у события id={s[0]}, запись удалена");
                    await _eventQueue.DeleteAsync(s[0], token);
                    _retries.Remove(s[0]);
                    continue;
                }

                if (blockTime >= now) continue;

                // ИЗМЕНЕНО (пункт 2): запись из events удаляется только после того,
                // как Innerage подтвердил блокировку. Раньше DeleteString вызывался
                // безусловно, и при недоступном Innerage задача терялась навсегда.
                if (!IsBlockAttemptDue(s[0], now)) continue;

                // ДОБАВЛЕНО: events хранит снимок карты на момент замера. Если сотрудника
                // или карту уже удалили/изменили в Innerage, старая команда возвращает 500
                // (например, Address=U7 больше не существует). Перед блокировкой
                // перечитываем актуальные данные по коду карты.
                string[] fresh = await Task.Run(() => _employeesDb.GetUserParam(s[1]), token);
                if (fresh == null)
                {
                    Logger.Warning($"events: карта {s[1]} отсутствует в employees, " +
                                   $"блокировка события id={s[0]} невозможна — запись удалена");
                    await _eventQueue.DeleteAsync(s[0], token);
                    _retries.Remove(s[0]);
                    continue;
                }

                if (await _innerageClient.BlockedUser(true,
                        fresh[0], fresh[2], fresh[3], token))
                {
                    // ИЗМЕНЕНО (пункт 5): удаление — тоже вне UI-потока и под семафором.
                    await _eventQueue.DeleteAsync(s[0], token);
                    _retries.Remove(s[0]);
                }
                else
                {
                    // Событие остаётся в events и будет повторено с нарастающей паузой.
                    ScheduleBlockRetry(s[0]);
                }
            }

            PruneBlockRetries(aliveIds);
        }

        // Пункт 2: состояние повторов для конкретного события. Хранится в памяти,
        // поэтому после перезапуска приложения события из events пробуются сразу.
        private sealed class BlockRetryState
        {
            public int Failures { get; set; }
            public DateTime NextAttempt { get; set; }
        }

        private bool IsBlockAttemptDue(string id, DateTime now)
        {
            return !_retries.TryGetValue(id, out BlockRetryState state) || state.NextAttempt <= now;
        }

        private void ScheduleBlockRetry(string id)
        {
            if (!_retries.TryGetValue(id, out BlockRetryState state))
            {
                state = new BlockRetryState();
                _retries[id] = state;
            }

            state.Failures++;

            // Пауза 5, 10, 20, 40, 80, 160, 300, 300... секунд: не долбим недоступный
            // Innerage каждые 5 секунд и не заливаем лог одинаковыми предупреждениями.
            int delaySeconds = CalculateDelaySeconds(state.Failures);
            state.NextAttempt = DateTime.Now.AddSeconds(delaySeconds);

            if (state.Failures == 1)
            {
                Logger.Warning($"Innerage: блокировка события id={id} не выполнена, событие оставлено в events, " +
                               $"повтор через {delaySeconds} с");
            }
        }

        internal static int CalculateDelaySeconds(int failures)
        {
            return Math.Min(5 * (int)Math.Pow(2, Math.Min(failures - 1, 6)), 300);
        }

        private void PruneBlockRetries(HashSet<string> aliveIds)
        {
            if (_retries.Count == 0) return;

            foreach (string id in _retries.Keys.Where(k => !aliveIds.Contains(k)).ToList())
                _retries.Remove(id);
        }

        public void Dispose()
        {
            _timer.Dispose();
        }
    }
}
