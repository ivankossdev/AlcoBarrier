using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    /// <summary>
    /// Список алкотестеров и жизненный цикл их опроса. Создание контекстов,
    /// запуск, остановка и перезапуск перенесены из MainForm без изменения
    /// последовательности действий.
    /// </summary>
    internal sealed class AlcoDevicePool
    {
        private readonly SettingsDB _settingsDb;
        private readonly MeasurementProcessor _measurementProcessor;
        private readonly DeviceHealthMonitor _healthMonitor;
        private readonly Func<string, IAlcoReader> _readerFactory;
        private readonly object _lock = new object();
        private readonly List<AlcoDeviceContext> _devices = new List<AlcoDeviceContext>();

        internal AlcoDevicePool(SettingsDB settingsDb, MeasurementProcessor measurementProcessor,
            DeviceHealthMonitor healthMonitor, Func<string, IAlcoReader> readerFactory = null)
        {
            _settingsDb = settingsDb ?? throw new ArgumentNullException(nameof(settingsDb));
            _measurementProcessor = measurementProcessor ??
                                    throw new ArgumentNullException(nameof(measurementProcessor));
            _healthMonitor = healthMonitor ?? throw new ArgumentNullException(nameof(healthMonitor));
            _readerFactory = readerFactory ?? (ip => new RequestAlcoReader(ip));

            LoadDevicesFromSettings();
        }

        internal AlcoDeviceContext[] GetDeviceSnapshot()
        {
            lock (_lock)
            {
                return _devices.ToArray();
            }
        }

        internal void StartPolling(CancellationToken token)
        {
            AlcoDeviceContext[] devices = GetDeviceSnapshot();
            if (devices.Length == 0)
            {
                Logger.Warning("Алкотестеры не настроены: опрос не запущен");
                return;
            }

            foreach (AlcoDeviceContext context in devices)
            {
                // Защита от повторного запуска: если опрос уже идёт, старый цикл
                // нужно остановить, иначе появятся два параллельных опроса устройства.
                try
                {
                    context.Cts?.Cancel();
                    context.Cts?.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Алкотестер {context.IpAddress}: ошибка остановки опроса: {ex.Message}");
                }

                context.Cts = CancellationTokenSource.CreateLinkedTokenSource(token);

                var polling = new AlcoPollingService(
                    (request, ct) => context.Reader.GetRequestCmd(request, ct),
                    () => _settingsDb.GetAlcoDeviceCheckpoint(context.IpAddress),
                    value => _settingsDb.SetAlcoDeviceCheckpoint(context.IpAddress, value),
                    (result, ct) => _measurementProcessor.ProcessAsync(result, context.IpAddress, ct),
                    (ms, ct) => Task.Delay(ms, ct),
                    info: message => Logger.Info($"[{context.IpAddress}] {message}"),
                    warning: message => Logger.Warning($"[{context.IpAddress}] {message}"),
                    health: (connected, failures) =>
                        _healthMonitor.ReportAlcoHealth(context.IpAddress, connected, failures));

                _ = polling.RunAsync(context.Cts.Token);
            }
        }

        internal void StopAll()
        {
            List<AlcoDeviceContext> devices;
            lock (_lock)
            {
                devices = new List<AlcoDeviceContext>(_devices);
                _devices.Clear();
            }

            foreach (AlcoDeviceContext device in devices)
            {
                try
                {
                    device.Cts?.Cancel();
                    device.Cts?.Dispose();
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Алкотестер {device.IpAddress}: ошибка остановки опроса: {ex.Message}");
                }

                try
                {
                    device.Reader?.Dispose();
                }
                catch
                {
                    // Не критично при перезапуске опроса.
                }
            }
        }

        internal void Restart(CancellationToken token)
        {
            StopAll();
            List<AlcoDeviceContext> devices = LoadDevicesFromSettings();
            StartPolling(token);

            Logger.Info($"Алкотестеры: опрос перезапущен, устройств: {devices.Count}");
        }

        private List<AlcoDeviceContext> LoadDevicesFromSettings()
        {
            var loaded = new List<AlcoDeviceContext>();
            foreach (AlcoDeviceSetting device in _settingsDb.GetAlcoDevices())
            {
                loaded.Add(new AlcoDeviceContext
                {
                    IpAddress = device.IpAddress,
                    Name = device.Name,
                    Reader = _readerFactory(device.IpAddress)
                });
            }

            lock (_lock)
            {
                _devices.Clear();
                _devices.AddRange(loaded);
            }

            _healthMonitor.SyncDevices(loaded.Select(d => d.IpAddress));
            return loaded;
        }
    }
}
