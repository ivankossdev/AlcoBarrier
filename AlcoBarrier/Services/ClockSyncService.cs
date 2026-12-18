using System;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    /// <summary>
    /// Синхронизация часов алкотестеров: интервалы 24 часа и 10 минут при ошибке,
    /// защита от параллельного запуска. Логика перенесена из MainForm без изменений.
    /// </summary>
    internal sealed class ClockSyncService : IDisposable
    {
        private static readonly TimeSpan NormalInterval = TimeSpan.FromHours(24);
        private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(10);

        private readonly SettingsDB _settingsDb;
        private readonly Func<AlcoDeviceContext[]> _getDevices;
        private readonly DeviceClockRegistry _clockOffsets;
        private readonly Timer _timer;
        private int _busy;

        internal ClockSyncService(SettingsDB settingsDb, Func<AlcoDeviceContext[]> getDevices,
            DeviceClockRegistry clockOffsets = null)
        {
            _settingsDb = settingsDb ?? throw new ArgumentNullException(nameof(settingsDb));
            _getDevices = getDevices ?? throw new ArgumentNullException(nameof(getDevices));
            _clockOffsets = clockOffsets ?? new DeviceClockRegistry();
            _timer = new Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
        }

        internal void Start(CancellationToken token)
        {
            if (!_settingsDb.GetSyncDeviceClock())
            {
                Logger.Info("Часы устройства: синхронизация отключена настройкой");
                return;
            }

            SetClockSyncNormal();
            _ = SynchronizeAsync(token);
        }

        /// <summary>Применяет настройку SyncDeviceClock после диалога настроек.</summary>
        internal void ApplySettings(CancellationToken token)
        {
            if (_settingsDb.GetSyncDeviceClock())
            {
                SetClockSyncNormal();
                _ = SynchronizeAsync(token);
            }
            else
            {
                StopTimer();
                Logger.Info("Часы устройства: синхронизация отключена настройкой");
            }
        }

        private void SetClockSyncRetry()
        {
            SetTimer(RetryInterval);
        }

        private void SetClockSyncNormal()
        {
            SetTimer(NormalInterval);
        }

        private void SetTimer(TimeSpan interval)
        {
            int intervalMs = (int)interval.TotalMilliseconds;
            _timer.Change(intervalMs, intervalMs);
        }

        private void StopTimer()
        {
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        private async void OnTimer(object state)
        {
            try
            {
                await SynchronizeAsync(Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Error("ClockSyncTimer error", ex);
            }
        }

        private CancellationToken _token;

        private CancellationToken Token
        {
            get { return _token; }
        }

        internal async Task SynchronizeAsync(CancellationToken token)
        {
            _token = token;

            if (Interlocked.Exchange(ref _busy, 1) != 0)
                return;

            try
            {
                if (!_settingsDb.GetSyncDeviceClock())
                {
                    StopTimer();
                    Logger.Info("Часы устройства: синхронизация отключена настройкой");
                    return;
                }

                token.ThrowIfCancellationRequested();

                AlcoDeviceContext[] devices = _getDevices();
                if (devices.Length == 0)
                {
                    SetClockSyncNormal();
                    Logger.Info("Часы устройств: алкотестеры не настроены");
                    return;
                }

                bool retry = false;
                foreach (AlcoDeviceContext device in devices)
                {
                    token.ThrowIfCancellationRequested();
                    if (await SyncAlcoClockDeviceAsync(device, token))
                        retry = true;
                }

                if (retry)
                    SetClockSyncRetry();
                else
                    SetClockSyncNormal();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                SetClockSyncRetry();
                Logger.Warning($"Часы устройства: ошибка синхронизации: {ExceptionText.Describe(ex)}; повтор через 10 мин");
            }
            finally
            {
                Interlocked.Exchange(ref _busy, 0);
            }
        }

        /// <summary>Возвращает true, если нужен повтор синхронизации этого устройства.</summary>
        private async Task<bool> SyncAlcoClockDeviceAsync(AlcoDeviceContext device,
            CancellationToken token)
        {
            try
            {
                string stat = await device.Reader.GetRequestCmd(
                    AlcoClockSync.BuildGetStatCommand(), token);

                if (string.IsNullOrEmpty(stat) || stat.StartsWith("Message :", StringComparison.Ordinal))
                {
                    Logger.Warning($"Часы устройства [{device.IpAddress}]: не удалось получить статус: " +
                                   $"{RequestAlcoReader.Snippet(stat)}; повтор через 10 мин");
                    return true;
                }

                if (!AlcoClockSync.IsDeviceIdle(stat))
                {
                    Logger.Info($"Часы устройства [{device.IpAddress}]: не в режиме ожидания, " +
                                "синхронизация отложена на 10 минут");
                    return true;
                }

                string timeJson = await device.Reader.GetRequestCmd(
                    AlcoClockSync.BuildGetTimeCommand(), token);

                if (!AlcoClockSync.TryParseDeviceTime(timeJson,
                        out DateTime deviceTime, out string parseError))
                {
                    Logger.Warning($"Часы устройства [{device.IpAddress}]: {parseError}; " +
                                   "повтор через 10 мин");
                    return true;
                }

                DateTime pcTime = DateTime.Now;
                _clockOffsets.SetOffset(device.IpAddress, deviceTime - pcTime);

                if (!AlcoClockSync.IsDriftSignificant(deviceTime, pcTime, out TimeSpan drift))
                {
                    Logger.Info($"Часы устройства [{device.IpAddress}]: " +
                                $"расхождение {AlcoClockSync.FormatDrift(drift)}, в норме");
                    return false;
                }

                Logger.Info($"Часы устройства [{device.IpAddress}]: " +
                            $"расхождение {AlcoClockSync.FormatDrift(drift)}, синхронизация...");

                string setResult = await device.Reader.GetRequestCmd(
                    AlcoClockSync.BuildSetTimeCommand(pcTime), token);

                if (!AlcoClockSync.IsSetTimeSuccess(setResult))
                {
                    Logger.Warning($"Часы устройства [{device.IpAddress}]: не удалось установить время: " +
                                   $"{RequestAlcoReader.Snippet(setResult)}; повтор через 10 мин");
                    return true;
                }

                // После установки часов устройство идёт по времени ПК. Смещение
                // сбрасываем, чтобы новые замеры не корректировались старым дрейфом.
                _clockOffsets.SetOffset(device.IpAddress, TimeSpan.Zero);
                Logger.Info($"Часы устройства [{device.IpAddress}] синхронизированы");
                return false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Часы устройства [{device.IpAddress}]: ошибка синхронизации: " +
                               $"{ExceptionText.Describe(ex)}; повтор через 10 мин");
                return true;
            }
        }

        public void Dispose()
        {
            _timer.Dispose();
        }
    }
}
