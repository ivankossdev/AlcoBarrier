using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    internal sealed class SystemInfoReceivedEventArgs : EventArgs
    {
        internal SystemInfoReceivedEventArgs(string text)
        {
            Text = text;
        }

        internal string Text { get; }
    }

    internal sealed class SettingsApplyResult
    {
        internal SettingsApplyResult(int gridRowsLimit, string changedDataPath)
        {
            GridRowsLimit = gridRowsLimit;
            ChangedDataPath = changedDataPath;
        }

        internal int GridRowsLimit { get; }
        internal string ChangedDataPath { get; }
    }

    /// <summary>
    /// Composition root приложения: создаёт инфраструктуру и сервисы, запускает
    /// фоновые подсистемы и останавливает их при выходе. UI получает только
    /// события и команды, необходимые для отображения и диалогов.
    /// </summary>
    internal sealed class AppHost : IDisposable
    {
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly SettingsDB _settingsDb;
        private readonly EmloeyesDB _employeesDb;
        private readonly EventsDB _eventsDb;
        private readonly LogUsersStore _logUsersStore;
        private readonly MyJson _myJson;
        private readonly RequestInner _innerageClient;
        private readonly EmployeeSyncService _employeeSyncService;
        private readonly LogRetentionService _logRetentionService;
        private readonly EventQueue _eventQueue;
        private readonly MeasurementProcessor _measurementProcessor;
        private readonly BlockRetryScheduler _blockRetryScheduler;
        private readonly DeviceHealthMonitor _deviceHealthMonitor;
        private readonly AlcoDevicePool _alcoDevicePool;
        private readonly ClockSyncService _clockSyncService;
        private readonly CardOperationLock _cardLocks = new CardOperationLock();
        private readonly DeviceClockRegistry _clockOffsets = new DeviceClockRegistry();
        private int _logRetentionDays;
        private bool _started;
        private bool _shutdown;

        internal AppHost()
        {
            // ИЗМЕНЕНО (P1): данные и логи живут в постоянном каталоге
            // (%ProgramData%\AlcoBarrier), а не в текущем рабочем каталоге процесса.
            DataDirectory.Initialize();
            Logger.Initialize(Path.Combine(DataDirectory.RootPath, "logs"));

            _settingsDb = new SettingsDB("settings") { Path = DataDirectory.SettingsPath };
            _settingsDb.CreateDB();
            EnsureSettings(_settingsDb);

            DataDirectory.SetDataPath(_settingsDb.GetDataPath());
            Logger.Initialize(DataDirectory.LogsPath);
            _logRetentionService = new LogRetentionService(_settingsDb, DataDirectory.LogsPath);
            _logRetentionDays = _settingsDb.GetLogRetentionDays();

            new EmloeyesDB("employees") { Path = DataDirectory.DataPath }.CreateDB();
            new EventsDB("events") { Path = DataDirectory.DataPath }.CreateDB();
            // loguser теперь месячный: активную базу создаёт LogUsersStore.

            string[] ParamsInner = _settingsDb.GetSettingString(_settingsDb.InnerTable);
            List<AlcoDeviceSetting> devices = _settingsDb.GetAlcoDevices();

            // ИЗМЕНЕНО (P1): все рабочие базы — в каталоге данных.
            _employeesDb = new EmloeyesDB("employees") { Path = DataDirectory.DataPath };
            _eventsDb = new EventsDB("events") { Path = DataDirectory.DataPath };
            _logUsersStore = new LogUsersStore(DataDirectory.DataPath,
                devices.Count > 0 ? devices[0].IpAddress : null);

            _innerageClient = new RequestInner(ParamsInner[0], ParamsInner[1], ParamsInner[2]);
            _employeeSyncService = new EmployeeSyncService(_innerageClient, _employeesDb);
            _employeeSyncService.StatusChanged += (sender, args) =>
                EmployeeSyncStatusChanged?.Invoke(this, args);

            // ДОБАВЛЕНО (P2.4): MyJson ищет карты в employees.db каталога данных,
            // а не в текущем рабочем каталоге процесса.
            _myJson = new MyJson(DataDirectory.DataPath);

            _eventQueue = new EventQueue(_eventsDb);
            _measurementProcessor = new MeasurementProcessor(_myJson, _logUsersStore, _employeesDb,
                _innerageClient, _eventQueue, _cardLocks, _clockOffsets);
            _measurementProcessor.MeasurementReceived += (sender, args) =>
                MeasurementReceived?.Invoke(this, args);

            _blockRetryScheduler = new BlockRetryScheduler(_employeesDb, _innerageClient, _eventQueue,
                _cardLocks);

            _deviceHealthMonitor = new DeviceHealthMonitor(_innerageClient);
            _deviceHealthMonitor.HealthChanged += (sender, args) =>
                HealthChanged?.Invoke(this, args);

            _alcoDevicePool = new AlcoDevicePool(_settingsDb, _measurementProcessor, _deviceHealthMonitor);
            _clockSyncService = new ClockSyncService(_settingsDb,
                () => _alcoDevicePool.GetDeviceSnapshot(), _clockOffsets);

            // ИЗМЕНЕНО (P1): сколько последних замеров держать в таблице.
            GridRowsLimit = _settingsDb.GetGridRowsLimit();

            // ИЗМЕНЕНО (P1): автозапуск при входе в систему.
            Autostart.Apply(_settingsDb.GetAutostart());
        }

        internal SettingsDB SettingsDb
        {
            get { return _settingsDb; }
        }

        internal LogUsersStore LogUsersStore
        {
            get { return _logUsersStore; }
        }

        internal int GridRowsLimit { get; private set; }

        internal event EventHandler<EmployeeSyncStatusEventArgs> EmployeeSyncStatusChanged;
        internal event EventHandler<MeasurementReceivedEventArgs> MeasurementReceived;
        internal event EventHandler<ConnectionHealthChangedEventArgs> HealthChanged;
        internal event EventHandler<SystemInfoReceivedEventArgs> SystemInfoReceived;

        internal void Start()
        {
            if (_started || _shutdown)
                return;

            _started = true;
            _logRetentionService.Start();
            _blockRetryScheduler.Start(_cts.Token);
            _ = InitializeAsync(_cts.Token);
        }

        private async Task InitializeAsync(CancellationToken token)
        {
            try
            {
                string result = await _innerageClient.GetSystemInfo(token);
                if (!token.IsCancellationRequested)
                    SystemInfoReceived?.Invoke(this, new SystemInfoReceivedEventArgs(result));
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Error("SystemInfo error", ex);
            }

            if (token.IsCancellationRequested) return;

            // ИЗМЕНЕНО (P1): проверка Check_Databases удалена — базы только что созданы
            // в InitializeData, повторная проверка всегда возвращала true.

            try
            {
                await _employeeSyncService.SynchronizeAsync(token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Error("SychroInnerDB error", ex);
            }

            if (!token.IsCancellationRequested)
            {
                // ИЗМЕНЕНО (P0.5): после стартовой синхронизации включаем периодическую.
                _employeeSyncService.StartPeriodic(_settingsDb.GetSyncMinutes(), token);
                // Сначала запускаем синхронизацию часов, чтобы как можно раньше получить
                // смещения для корректного порядка операций по картам.
                _clockSyncService.Start(token);
                _alcoDevicePool.StartPolling(token);
                _deviceHealthMonitor.Start(token);
            }
        }

        /// <summary>
        /// Применяет настройки после диалога. Возвращает данные, необходимые UI:
        /// новый лимит строк и путь, о смене которого нужно сообщить пользователю.
        /// </summary>
        internal SettingsApplyResult ApplySettings(bool restartDevices)
        {
            int gridRowsLimit = _settingsDb.GetGridRowsLimit();
            Autostart.Apply(_settingsDb.GetAutostart());

            int syncMinutes = _settingsDb.GetSyncMinutes();
            _employeeSyncService.StartPeriodic(syncMinutes, _cts.Token);

            if (restartDevices)
                _alcoDevicePool.Restart(_cts.Token);

            _clockSyncService.ApplySettings(_cts.Token);

            int logRetentionDays = _settingsDb.GetLogRetentionDays();
            if (logRetentionDays != _logRetentionDays)
            {
                _logRetentionDays = logRetentionDays;
                try
                {
                    _logRetentionService.ApplySettings();
                }
                catch (Exception ex)
                {
                    Logger.Error("LogRetention error", ex);
                }
            }

            string configuredPath = _settingsDb.GetDataPath();
            string effectivePath = string.IsNullOrWhiteSpace(configuredPath)
                ? DataDirectory.RootPath
                : Path.GetFullPath(configuredPath);
            string changedDataPath =
                string.Equals(effectivePath, DataDirectory.DataPath, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : effectivePath;

            GridRowsLimit = gridRowsLimit;
            Logger.Info($"Настройки применены: sync={syncMinutes}мин, " +
                        $"grid={gridRowsLimit} строк");

            return new SettingsApplyResult(gridRowsLimit, changedDataPath);
        }

        internal ConnectionHealthSnapshot GetHealthSnapshot()
        {
            return _deviceHealthMonitor.GetSnapshot();
        }

        internal void Shutdown()
        {
            if (_shutdown)
                return;

            _shutdown = true;

            _employeeSyncService?.Dispose();
            _logRetentionService?.Dispose();
            _blockRetryScheduler?.Dispose();
            _clockSyncService?.Dispose();
            _deviceHealthMonitor?.Dispose();

            _cts.Cancel();
            _alcoDevicePool?.StopAll();
            _innerageClient?.Dispose();
        }

        public void Dispose()
        {
            Shutdown();
        }

        private static void EnsureSettings(SettingsDB setDb)
        {
            if (setDb.GetCountId(setDb.InnerTable) == 0)
            {
                setDb.WriteSettingsInner(setDb.InnerTable, "127.0.0.1", "", "", "0", "5");
                Logger.Info("settings.db: setInner initialized with defaults (ip=127.0.0.1, block=0h 5m)");
            }

            if (setDb.GetCountId(setDb.AlcoTable) == 0)
            {
                setDb.WriteSettingsAlco(setDb.AlcoTable, "127.0.0.1");
                Logger.Info("settings.db: setAlco initialized with defaults (ip=127.0.0.1)");
            }

            setDb.EnsureAlcoDevices();
        }
    }
}
