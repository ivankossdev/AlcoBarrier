using System;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    public enum EmployeeSyncStatusKind
    {
        Running,
        Canceled,
        NoResponse,
        XmlParseError,
        StructureMissing,
        EmptyCards,
        Success,
        Failed
    }

    public sealed class EmployeeSyncStatusEventArgs : EventArgs
    {
        public EmployeeSyncStatusEventArgs(EmployeeSyncStatusKind kind, string error, int cardCount,
            DateTime timestamp)
        {
            Kind = kind;
            Error = error;
            CardCount = cardCount;
            Timestamp = timestamp;
        }

        public EmployeeSyncStatusKind Kind { get; }
        public string Error { get; }
        public int CardCount { get; }
        public DateTime Timestamp { get; }
    }

    /// <summary>
    /// Синхронизация сотрудников из Innerage: первичный запуск, периодический
    /// таймер и состояние операции. Логика перенесена из MainForm без изменений.
    /// </summary>
    public sealed class EmployeeSyncService : IDisposable
    {
        private readonly IInnerageClient _innerageClient;
        private readonly EmloeyesDB _employeesDb;
        private readonly Timer _timer;
        private int _syncBusy;
        private CancellationToken _periodicToken;

        public EmployeeSyncService(IInnerageClient innerageClient, EmloeyesDB employeesDb)
        {
            _innerageClient = innerageClient ?? throw new ArgumentNullException(nameof(innerageClient));
            _employeesDb = employeesDb ?? throw new ArgumentNullException(nameof(employeesDb));
            _timer = new Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
        }

        public event EventHandler<EmployeeSyncStatusEventArgs> StatusChanged;

        /// <summary>
        /// Одна синхронизация. Параллельный вызов игнорируется, как и раньше.
        /// Исключения пробрасываются вызывающему — обработка логов остаётся на нём.
        /// </summary>
        public async Task SynchronizeAsync(CancellationToken token)
        {
            if (Interlocked.CompareExchange(ref _syncBusy, 1, 0) != 0)
                return;

            RaiseStatus(EmployeeSyncStatusKind.Running);

            try
            {
                // ИЗМЕНЕНО (этап 3): получаем список карт и атомарно заменяем таблицу
                // в рамках одной транзакции. Если связь оборвется на середине — база останется старой.
                UsersParseResult parsed = await _innerageClient.GetDictUsers(token);
                if (token.IsCancellationRequested)
                {
                    RaiseStatus(EmployeeSyncStatusKind.Canceled);
                    return;
                }

                // ИЗМЕНЕНО (пункт 1): неудачный или пустой ответ Innerage больше не обнуляет employees.
                // ИЗМЕНЕНО (рефакторинг XmlHandler): различаем сетевую ошибку, неразобранный XML,
                // отсутствие ожидаемой структуры и честно пустой список карт — в каждом случае
                // база остаётся прежней, но в лог пишется своя причина.
                if (parsed == null)
                {
                    RaiseStatus(EmployeeSyncStatusKind.NoResponse);
                    Logger.Error("SychroInnerDB: не удалось получить ответ от Innerage, " +
                                 "локальная база employees оставлена без изменений");
                    return;
                }

                if (!parsed.XmlParsed)
                {
                    RaiseStatus(EmployeeSyncStatusKind.XmlParseError,
                        parsed.Error ?? "неизвестная ошибка");
                    Logger.Error($"SychroInnerDB: ответ Innerage не разобран ({parsed.Error}), " +
                                 $"локальная база employees оставлена без изменений");
                    return;
                }

                if (!parsed.StructureFound)
                {
                    RaiseStatus(EmployeeSyncStatusKind.StructureMissing, parsed.Warning);
                    Logger.Warning($"SychroInnerDB: в ответе Innerage нет ожидаемой структуры ({parsed.Warning}), " +
                                   $"локальная база employees оставлена без изменений");
                    return;
                }

                if (parsed.Cards.Count == 0)
                {
                    RaiseStatus(EmployeeSyncStatusKind.EmptyCards, parsed.Warning);
                    Logger.Warning($"SychroInnerDB: Innerage не вернул ни одной карты ({parsed.Warning}), " +
                                   $"локальная база employees оставлена без изменений");
                    return;
                }

                if (!string.IsNullOrEmpty(parsed.Warning))
                    Logger.Warning($"SychroInnerDB: {parsed.Warning}");

                await Task.Run(() => _employeesDb.ReplaceAll(parsed.Cards), token);

                RaiseStatus(EmployeeSyncStatusKind.Success, null, parsed.Cards.Count);
                Logger.Info($"SychroInnerDB: employees синхронизирована, карт: {parsed.Cards.Count}");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                RaiseStatus(EmployeeSyncStatusKind.Canceled);
                throw;
            }
            catch (Exception ex)
            {
                RaiseStatus(EmployeeSyncStatusKind.Failed, ex.Message);
                throw;
            }
            finally
            {
                Interlocked.Exchange(ref _syncBusy, 0);
            }
        }

        /// <summary>
        /// Запускает или перезапускает периодическую синхронизацию по значению
        /// SyncMinutes. Значение &lt;= 0 отключает периодический запуск.
        /// </summary>
        public void StartPeriodic(int minutes, CancellationToken token)
        {
            _periodicToken = token;

            if (minutes <= 0)
            {
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
                Logger.Info("SychroInnerDB: периодическая синхронизация отключена (SyncMinutes <= 0)");
                return;
            }

            const int maxMinutes = 24 * 60;
            int intervalMinutes = Math.Min(minutes, maxMinutes);
            int intervalMs = intervalMinutes * 60 * 1000;

            _timer.Change(intervalMs, intervalMs);
            Logger.Info($"SychroInnerDB: периодическая синхронизация каждые {intervalMinutes} мин");
        }

        private async void OnTimer(object state)
        {
            try
            {
                await SynchronizeAsync(_periodicToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                Logger.Error("SyncTimer error", ex);
            }
        }

        private void RaiseStatus(EmployeeSyncStatusKind kind, string error = null, int cardCount = 0)
        {
            StatusChanged?.Invoke(this,
                new EmployeeSyncStatusEventArgs(kind, error, cardCount, DateTime.Now));
        }

        public void Dispose()
        {
            _timer.Dispose();
        }
    }
}
