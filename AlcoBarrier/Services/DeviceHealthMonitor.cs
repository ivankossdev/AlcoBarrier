using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    internal sealed class ConnectionHealthChangedEventArgs : EventArgs
    {
        internal ConnectionHealthChangedEventArgs(string notificationMessage, bool notificationIsError)
        {
            NotificationMessage = notificationMessage;
            NotificationIsError = notificationIsError;
        }

        internal string NotificationMessage { get; }
        internal bool NotificationIsError { get; }
    }

    internal sealed class ConnectionHealthSnapshot
    {
        private readonly Dictionary<string, bool> _alcoOnline;
        private readonly Dictionary<string, int> _alcoFailures;

        internal ConnectionHealthSnapshot(bool? innerageOnline, string innerageError,
            IReadOnlyList<string> deviceAddresses, Dictionary<string, bool> alcoOnline,
            Dictionary<string, int> alcoFailures)
        {
            InnerageOnline = innerageOnline;
            InnerageError = innerageError;
            DeviceAddresses = deviceAddresses;
            _alcoOnline = alcoOnline;
            _alcoFailures = alcoFailures;
        }

        internal bool? InnerageOnline { get; }
        internal string InnerageError { get; }
        internal IReadOnlyList<string> DeviceAddresses { get; }

        internal bool TryGetAlcoOnline(string ipAddress, out bool online)
        {
            return _alcoOnline.TryGetValue(ipAddress, out online);
        }

        internal int GetAlcoFailures(string ipAddress)
        {
            return _alcoFailures.TryGetValue(ipAddress, out int failures) ? failures : 0;
        }
    }

    /// <summary>
    /// Watchdog Innerage и состояние связи алкотестеров. Логика перенесена из
    /// MainForm без изменения порогов, сообщений, журналирования и уведомлений.
    /// UI получает изменения через событие HealthChanged.
    /// </summary>
    internal sealed class DeviceHealthMonitor : IDisposable
    {
        private static readonly TimeSpan WatchdogInterval = TimeSpan.FromSeconds(30);

        private readonly IInnerageClient _innerageClient;
        private readonly Timer _watchdogTimer;
        private readonly object _lock = new object();

        private readonly Dictionary<string, bool> _alcoOnline =
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _alcoFailures =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private bool? _innerageOnline;
        private int _innerageFailures;
        private string _innerageError;

        private List<string> _deviceAddresses = new List<string>();
        private HashSet<string> _deviceAddressSet =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private int _watchdogBusy;
        private CancellationToken _watchdogToken;

        internal DeviceHealthMonitor(IInnerageClient innerageClient)
        {
            _innerageClient = innerageClient ?? throw new ArgumentNullException(nameof(innerageClient));
            _watchdogTimer = new Timer(OnWatchdogTimer, null, Timeout.Infinite, Timeout.Infinite);
        }

        internal event EventHandler<ConnectionHealthChangedEventArgs> HealthChanged;

        /// <summary>
        /// Возникает только при переходе состояния Innerage offline → online.
        /// Используется планировщиком для немедленного повтора отложенных операций.
        /// </summary>
        internal event EventHandler InnerageRecovered;

        internal void Start(CancellationToken token)
        {
            _watchdogToken = token;
            int intervalMs = (int)WatchdogInterval.TotalMilliseconds;
            _watchdogTimer.Change(intervalMs, intervalMs);

            _ = CheckInnerageAsync(token);
        }

        private async void OnWatchdogTimer(object state)
        {
            try
            {
                await CheckInnerageAsync(_watchdogToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Error("Watchdog timer error", ex);
            }
        }

        internal async Task CheckInnerageAsync(CancellationToken token)
        {
            if (Interlocked.Exchange(ref _watchdogBusy, 1) != 0)
                return;

            try
            {
                token.ThrowIfCancellationRequested();
                string error = await _innerageClient.CheckAvailabilityAsync(token);
                UpdateInnerageHealth(error == null, error);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                UpdateInnerageHealth(false, ExceptionText.Describe(ex));
            }
            finally
            {
                Interlocked.Exchange(ref _watchdogBusy, 0);
            }
        }

        internal void UpdateInnerageHealth(bool online, string error)
        {
            string logMessage = null;
            bool logWarning = false;
            string notificationMessage = null;
            bool notificationIsError = false;
            bool recovered = false;

            lock (_lock)
            {
                if (online)
                {
                    bool wasOffline = _innerageOnline == false;
                    _innerageOnline = true;
                    _innerageFailures = 0;
                    _innerageError = null;

                    if (wasOffline)
                    {
                        logMessage = "Watchdog: Innerage восстановлен";
                        notificationMessage = "Связь с Innerage восстановлена.";
                        recovered = true;
                    }
                }
                else
                {
                    _innerageFailures++;
                    _innerageError = error;

                    if (_innerageFailures >= 3 && _innerageOnline != false)
                    {
                        _innerageOnline = false;
                        logMessage = $"Watchdog: Innerage недоступен " +
                                     $"({_innerageFailures} проверки подряд): {error}";
                        logWarning = true;
                        notificationMessage = "Нет связи с Innerage. Проверьте сеть и настройки.";
                        notificationIsError = true;
                    }
                }
            }

            LogHealthMessage(logMessage, logWarning);
            RaiseHealthChanged(notificationMessage, notificationIsError);

            if (recovered)
                InnerageRecovered?.Invoke(this, EventArgs.Empty);
        }

        internal void SyncDevices(IEnumerable<string> addresses)
        {
            var list = addresses != null ? addresses.ToList() : new List<string>();
            var set = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);

            lock (_lock)
            {
                _deviceAddresses = list;
                _deviceAddressSet = set;

                var stale = new List<string>();
                foreach (string ip in _alcoOnline.Keys)
                {
                    if (!set.Contains(ip))
                        stale.Add(ip);
                }

                foreach (string ip in stale)
                {
                    _alcoOnline.Remove(ip);
                    _alcoFailures.Remove(ip);
                }
            }

            RaiseHealthChanged(null, false);
        }

        internal void ReportAlcoHealth(string ipAddress, bool connected, int failures)
        {
            string logMessage = null;
            bool logWarning = false;
            string notificationMessage = null;
            bool notificationIsError = false;
            bool configured;

            lock (_lock)
            {
                configured = _deviceAddressSet.Contains(ipAddress);
                if (!configured)
                    return;

                _alcoFailures[ipAddress] = failures;
                bool known = _alcoOnline.TryGetValue(ipAddress, out bool wasOnline);

                if (connected)
                {
                    if (known && !wasOnline)
                    {
                        logMessage = $"Watchdog: алкотестер {ipAddress} восстановлен";
                        notificationMessage = $"Связь с алкотестером {ipAddress} восстановлена.";
                    }

                    _alcoOnline[ipAddress] = true;
                }
                else if (failures >= 3)
                {
                    if (!known || wasOnline)
                    {
                        logMessage = $"Watchdog: алкотестер {ipAddress} не отвечает " +
                                     $"({failures} ошибок подряд)";
                        logWarning = true;
                        notificationMessage = $"Нет связи с алкотестером {ipAddress}.";
                        notificationIsError = true;
                    }

                    _alcoOnline[ipAddress] = false;
                }
            }

            if (configured)
            {
                LogHealthMessage(logMessage, logWarning);
                RaiseHealthChanged(notificationMessage, notificationIsError);
            }
        }

        internal ConnectionHealthSnapshot GetSnapshot()
        {
            lock (_lock)
            {
                return new ConnectionHealthSnapshot(
                    _innerageOnline,
                    _innerageError,
                    _deviceAddresses.ToArray(),
                    new Dictionary<string, bool>(_alcoOnline, StringComparer.OrdinalIgnoreCase),
                    new Dictionary<string, int>(_alcoFailures, StringComparer.OrdinalIgnoreCase));
            }
        }

        private static void LogHealthMessage(string message, bool warning)
        {
            if (message == null)
                return;

            if (warning)
                Logger.Warning(message);
            else
                Logger.Info(message);
        }

        private void RaiseHealthChanged(string notificationMessage, bool notificationIsError)
        {
            HealthChanged?.Invoke(this,
                new ConnectionHealthChangedEventArgs(notificationMessage, notificationIsError));
        }

        public void Dispose()
        {
            _watchdogTimer.Dispose();
        }
    }
}
