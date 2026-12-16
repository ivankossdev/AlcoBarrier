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
        private readonly CardOperationLock _cardLocks;
        private readonly Timer _timer;
        private readonly Dictionary<string, BlockRetryState> _retries =
            new Dictionary<string, BlockRetryState>();
        private readonly object _retryLock = new object();

        private int _busy;
        private CancellationToken _token;

        internal BlockRetryScheduler(EmloeyesDB employeesDb, IInnerageClient innerageClient,
            EventQueue eventQueue, CardOperationLock cardLocks = null)
        {
            _employeesDb = employeesDb ?? throw new ArgumentNullException(nameof(employeesDb));
            _innerageClient = innerageClient ?? throw new ArgumentNullException(nameof(innerageClient));
            _eventQueue = eventQueue ?? throw new ArgumentNullException(nameof(eventQueue));
            _cardLocks = cardLocks ?? new CardOperationLock();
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

            foreach (string[] snapshot in scheduledEvents)
            {
                if (token.IsCancellationRequested) return;

                aliveIds.Add(snapshot[0]);

                // ИЗМЕНЕНО (P1): битая blockdate больше не обрывает весь проход таймера.
                // Такая запись нерабочая: фиксируем в логе и удаляем, остальные события
                // продолжают обрабатываться.
                if (!DateTime.TryParse(snapshot[6], CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out DateTime blockTime))
                {
                    Logger.Error($"events: некорректная blockdate '{snapshot[6]}' у события id={snapshot[0]}, запись удалена");
                    await _eventQueue.DeleteAsync(snapshot[0], token);
                    RemoveRetry(snapshot[0]);
                    continue;
                }

                if (blockTime >= now) continue;

                // ИЗМЕНЕНО (пункт 2): запись из events удаляется только после того,
                // как Innerage подтвердил операцию. Раньше DeleteString вызывался
                // безусловно, и при недоступном Innerage задача терялась навсегда.
                if (!IsBlockAttemptDue(snapshot[0], now)) continue;

                using (await _cardLocks.AcquireAsync(snapshot[1], token))
                {
                    // Пока ждали блокировку карты, обработка нового замера могла
                    // удалить или заменить это событие. Перечитываем его.
                    string[] s = await _eventQueue.GetEventAsync(snapshot[0], token);
                    if (s == null)
                        continue;

                    if (!DateTime.TryParse(s[6], CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out blockTime))
                    {
                        Logger.Error($"events: некорректная blockdate '{s[6]}' у события id={s[0]}, запись удалена");
                        await _eventQueue.DeleteAsync(s[0], token);
                        RemoveRetry(s[0]);
                        continue;
                    }

                    if (blockTime >= now) continue;
                    if (!IsBlockAttemptDue(s[0], now)) continue;

                    string operation = s.Length > 7 && !string.IsNullOrEmpty(s[7])
                        ? s[7]
                        : CardActions.Block;
                    bool isBlock = !string.Equals(operation, CardActions.Unblock,
                        StringComparison.OrdinalIgnoreCase);

                    long measuredTicks = 0;
                    if (s.Length > 8)
                    {
                        long.TryParse(s[8], NumberStyles.Integer, CultureInfo.InvariantCulture,
                            out measuredTicks);
                    }

                    if (measuredTicks > 0)
                    {
                        long lastTicks = await _eventQueue.GetLastMeasurementTicksAsync(s[1], token);
                        if (lastTicks > measuredTicks)
                        {
                            Logger.Info($"events: событие id={s[0]} устарело — у карты есть " +
                                        "более новый обработанный замер, запись удалена");
                            await _eventQueue.DeleteAsync(s[0], token);
                            RemoveRetry(s[0]);
                            continue;
                        }
                    }

                    // ДОБАВЛЕНО: events хранит снимок карты на момент замера. Если сотрудника
                    // или карту уже удалили/изменили в Innerage, старая команда возвращает 500
                    // (например, Address=U7 больше не существует). Перед операцией
                    // перечитываем актуальные данные по коду карты.
                    string[] fresh = await ResolveFreshCardAsync(s[1], token);
                    if (fresh == null)
                    {
                        string actionName = isBlock ? "блокировка" : "разблокировка";
                        ScheduleBlockRetry(s[0], isBlock, RetryReason.CardMapping,
                            $"events: карта {s[1]} не найдена или неоднозначна в employees, " +
                            $"{actionName} события id={s[0]} отложена; событие оставлено в events");
                        continue;
                    }

                    if (await _innerageClient.BlockedUser(isBlock,
                            fresh[0], fresh[2], fresh[3], token))
                    {
                        // ИЗМЕНЕНО (пункт 5): удаление — тоже вне UI-потока и под семафором.
                        await _eventQueue.DeleteAsync(s[0], token);
                        RemoveRetry(s[0]);
                    }
                    else
                    {
                        // Событие остаётся в events и будет повторено с нарастающей паузой.
                        ScheduleBlockRetry(s[0], isBlock, RetryReason.Innerage);
                    }
                }
            }

            PruneBlockRetries(aliveIds);
        }

        // Пункт 2: состояние повторов для конкретного события. Хранится в памяти,
        // поэтому после перезапуска приложения события из events пробуются сразу.
        private enum RetryReason
        {
            Innerage,
            CardMapping
        }

        private sealed class BlockRetryState
        {
            public int Failures { get; set; }
            public DateTime NextAttempt { get; set; }
            public RetryReason Reason { get; set; }
        }

        private bool IsBlockAttemptDue(string id, DateTime now)
        {
            lock (_retryLock)
            {
                return !_retries.TryGetValue(id, out BlockRetryState state) ||
                       state.NextAttempt <= now;
            }
        }

        private void RemoveRetry(string id)
        {
            lock (_retryLock)
            {
                _retries.Remove(id);
            }
        }

        /// <summary>
        /// Ищет актуальную карту по стабильному Wiegand-коду и всем его вариантам,
        /// которые использовались при первичном распознавании записи.
        /// </summary>
        private async Task<string[]> ResolveFreshCardAsync(string cardIdentity, CancellationToken token)
        {
            if (ulong.TryParse(cardIdentity, NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out ulong wiegandCode))
            {
                foreach (string candidate in MyJson.GetCardCodeCandidates(wiegandCode))
                {
                    string[] data = await Task.Run(
                        () => _employeesDb.GetUserParam(candidate, false), token);
                    if (data != null)
                        return data;
                }

                return null;
            }

            return await Task.Run(
                () => _employeesDb.GetUserParam(cardIdentity, false), token);
        }

        private void ScheduleBlockRetry(string id, bool isBlock, RetryReason reason,
            string firstFailureMessage = null)
        {
            int delaySeconds;
            bool firstFailure;

            lock (_retryLock)
            {
                if (!_retries.TryGetValue(id, out BlockRetryState state))
                {
                    state = new BlockRetryState();
                    _retries[id] = state;
                }

                state.Failures++;
                state.Reason = reason;

                // Пауза 5, 10, 20, 40, 80, 160, 300, 300... секунд: не долбим недоступный
                // Innerage каждые 5 секунд и не заливаем лог одинаковыми предупреждениями.
                delaySeconds = CalculateDelaySeconds(state.Failures);
                state.NextAttempt = DateTime.Now.AddSeconds(delaySeconds);
                firstFailure = state.Failures == 1;
            }

            if (firstFailure)
            {
                if (!string.IsNullOrEmpty(firstFailureMessage))
                {
                    Logger.Warning(firstFailureMessage);
                }
                else
                {
                    string actionName = isBlock ? "блокировка" : "разблокировка";
                    Logger.Warning($"Innerage: {actionName} события id={id} не выполнена, событие оставлено в events, " +
                                   $"повтор через {delaySeconds} с");
                }
            }
        }

        /// <summary>
        /// Watchdog сообщил, что Innerage снова доступен. События, ожидавшие именно
        /// Innerage, повторяем на ближайшем тике таймера, не дожидаясь их backoff.
        /// События, ожидающие появления карты в employees, не трогаем.
        /// </summary>
        internal void OnInnerageRecovered()
        {
            int count = ResetRetries(RetryReason.Innerage);
            if (count > 0)
                Logger.Info($"Innerage: восстановлен — немедленный повтор событий: {count}");
        }

        /// <summary>
        /// Синхронизация сотрудников завершилась успешно. События, ожидавшие
        /// сопоставления карты, пробуем сразу: возможно, нужная карта уже появилась.
        /// </summary>
        internal void OnEmployeesSynchronized()
        {
            int count = ResetRetries(RetryReason.CardMapping);
            if (count > 0)
                Logger.Info($"employees: синхронизирована — немедленный повтор событий, " +
                            $"ожидающих карту: {count}");
        }

        private int ResetRetries(RetryReason reason)
        {
            int count = 0;

            lock (_retryLock)
            {
                foreach (BlockRetryState state in _retries.Values)
                {
                    if (state.Reason != reason)
                        continue;

                    state.Failures = 0;
                    state.NextAttempt = DateTime.MinValue;
                    count++;
                }
            }

            return count;
        }

        internal static int CalculateDelaySeconds(int failures)
        {
            return Math.Min(5 * (int)Math.Pow(2, Math.Min(failures - 1, 6)), 300);
        }

        private void PruneBlockRetries(HashSet<string> aliveIds)
        {
            lock (_retryLock)
            {
                if (_retries.Count == 0) return;

                foreach (string id in _retries.Keys.Where(k => !aliveIds.Contains(k)).ToList())
                    _retries.Remove(id);
            }
        }

        public void Dispose()
        {
            _timer.Dispose();
        }
    }
}
