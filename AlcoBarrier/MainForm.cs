using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace AlcoBarrier
{
    public partial class MainForm : Form
    {
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private int _timerBusy;

        // ИЗМЕНЕНО (пункт 5): все обращения к events.db идут через этот семафор и
        // выполняются в пуле потоков — чтобы не блокировать UI и не пересекаться
        // между таймером и циклом опроса.
        private readonly SemaphoreSlim _eventsLock = new SemaphoreSlim(1, 1);

        // ИЗМЕНЕНО (пункт 2): состояние повторов блокировки по каждому событию events.id.
        private readonly Dictionary<string, BlockRetryState> _blockRetries = new Dictionary<string, BlockRetryState>();

        // ИЗМЕНЕНО (пункт 4): о том, что устройство не передаёт код карты, предупреждаем
        // один раз за запуск, чтобы не заливать лог каждым замером.
        private bool _cardNotReportedLogged;

        // ИЗМЕНЕНО (P0.5): периодическая синхронизация сотрудников.
        // Интервал берётся из settings.db (SyncMinutes), см. SettingsDB.GetSyncMinutes.
        private readonly System.Windows.Forms.Timer _syncTimer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer _logRetentionTimer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer _clockSyncTimer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer _watchdogTimer = new System.Windows.Forms.Timer();
        private int _clockSyncBusy;
        private int _watchdogBusy;
        private readonly Dictionary<string, bool> _alcoOnline =
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _alcoFailures =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private bool? _innerageOnline;
        private int _innerageFailures;
        private string _innerageError;

        private static readonly TimeSpan ClockSyncNormalInterval = TimeSpan.FromHours(24);
        private static readonly TimeSpan ClockSyncRetryInterval = TimeSpan.FromMinutes(10);
        private int _syncBusy;
        private int _syncMinutes;
        private int _gridRowsLimit = SettingsDB.DefaultGridRowsLimit;
        private SettingsDB _settingsDb;
        private NotifyIcon _notifyIcon;
        private bool _trayHintShown;
        private LogUserForm _logUserForm;
        private AlcoMemoryForm _alcoMemoryForm;
        private AlcoServiceForm _alcoServiceForm;
        private ToolStripStatusLabel _syncStatusLabel;
        private bool _exitRequested;

        public MainForm()
        {
            InitializeComponent();

            InitializeSyncStatusIndicator();

            // ИЗМЕНЕНО (P1): данные и логи живут в постоянном каталоге
            // (%ProgramData%\AlcoBarrier), а не в текущем рабочем каталоге процесса.
            DataDirectory.Initialize();
            Logger.Initialize(Path.Combine(DataDirectory.RootPath, "logs"));

            InitializeData();

            this.FormClosing += MainForm_FormClosing;

            InitClass();

            InitializeTray();

            _syncTimer.Tick += SyncTimer_Tick;

            _ = InitializeAsync(_cts.Token);
        }

        private void InitializeSyncStatusIndicator()
        {
            _syncStatusLabel = new ToolStripStatusLabel
            {
                Name = "syncStatusLabel",
                Text = "Синхронизация: —",
                AutoSize = true,
                Margin = new Padding(10, 3, 0, 2),
                ToolTipText = "Синхронизация сотрудников ещё не выполнялась"
            };

            statusStrip1.Items.Add(_syncStatusLabel);
        }

        private void SetSyncStatus(string text, Color color, string tooltip)
        {
            if (IsDisposed)
                return;

            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action(() => SetSyncStatus(text, color, tooltip)));
                }
                catch
                {
                    // Форма уже закрывается.
                }
                return;
            }

            if (_syncStatusLabel == null)
                return;

            _syncStatusLabel.Text = text;
            _syncStatusLabel.BackColor = color;
            _syncStatusLabel.ToolTipText = tooltip;
        }

        /// <summary>
        /// P1: settings.db всегда лежит в корневом каталоге (из него читается DataPath),
        /// остальные базы — в каталоге данных.
        /// </summary>
        private void InitializeData()
        {
            _settingsDb = new SettingsDB("settings") { Path = DataDirectory.SettingsPath };
            _settingsDb.CreateDB();
            EnsureSettings(_settingsDb);

            DataDirectory.SetDataPath(_settingsDb.GetDataPath());
            Logger.Initialize(DataDirectory.LogsPath);
            StartLogRetention();

            new EmloeyesDB("employees") { Path = DataDirectory.DataPath }.CreateDB();
            new EventsDB("events") { Path = DataDirectory.DataPath }.CreateDB();
            // loguser теперь месячный: активную базу создаёт LogUsersStore в InitClass.
        }

        private void EnsureSettings(SettingsDB setDb)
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

        EmloeyesDB emploeyesDB;
        EventsDB events;
        LogUsersStore logUsersStore;
        MyJson myJson;
        RequestInner requestInner;
        List<AlcoDeviceContext> _alcoDevices = new List<AlcoDeviceContext>();

        private sealed class AlcoDeviceContext
        {
            public string IpAddress;
            public string Name;
            public RequestAlcoReader Reader;
            public CancellationTokenSource Cts;
        }
        // ИЗМЕНЕНО: блокировка мгновенная, BlockHour/BlockMinute больше не используются.

        private void InitClass()
        {
            SettingsDB setDb = _settingsDb;

            string[] ParamsInner = setDb.GetSettingString(setDb.InnerTable);
            List<AlcoDeviceSetting> devices = setDb.GetAlcoDevices();

            // ИЗМЕНЕНО (P1): все рабочие базы — в каталоге данных.
            emploeyesDB = new EmloeyesDB("employees") { Path = DataDirectory.DataPath };
            events = new EventsDB("events") { Path = DataDirectory.DataPath };
            logUsersStore = new LogUsersStore(DataDirectory.DataPath,
                devices.Count > 0 ? devices[0].IpAddress : null);

            requestInner = new RequestInner(ParamsInner[0], ParamsInner[1], ParamsInner[2]);

            _alcoDevices.Clear();
            foreach (AlcoDeviceSetting device in devices)
            {
                _alcoDevices.Add(new AlcoDeviceContext
                {
                    IpAddress = device.IpAddress,
                    Name = device.Name,
                    Reader = new RequestAlcoReader(device.IpAddress)
                });
            }

            SyncWatchdogDeviceList();
            UpdateAlcoStatus();

            // ДОБАВЛЕНО (P2.4): MyJson ищет карты в employees.db каталога данных,
            // а не в текущем рабочем каталоге процесса.
            myJson = new MyJson(DataDirectory.DataPath);

            // ИЗМЕНЕНО: блокировка теперь мгновенная, BlockHour/BlockMinute не используются.

            // ИЗМЕНЕНО (P0.5): интервал периодической синхронизации.
            _syncMinutes = setDb.GetSyncMinutes();
            // ИЗМЕНЕНО (P1): сколько последних замеров держать в таблице.
            _gridRowsLimit = setDb.GetGridRowsLimit();

            // ИЗМЕНЕНО (P1): автозапуск при входе в систему.
            Autostart.Apply(setDb.GetAutostart());
        }

        private async Task InitializeAsync(CancellationToken token)
        {
            try
            {
                await SystemInfoAsync(token);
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
                await SychroInnerDBAsync(token);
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
                StartSyncTimer(_syncMinutes);
                StartPolling(token);
                StartClockSync(token);
                StartWatchdog(token);
            }
        }

        private void StartLogRetention()
        {
            int days = _settingsDb.GetLogRetentionDays();
            Logger.Info(days <= 0
                ? "Логи: автоочистка отключена (LogRetentionDays=0)"
                : $"Логи: хранение {days} дн.");

            CleanupOldLogs(days);
            Logger.Info($"Аудит Integriti: снимки хранятся {AuditStore.RetentionDays} дн.");
            AuditStore.Cleanup(AuditStore.RetentionDays);

            _logRetentionTimer.Interval = (int)TimeSpan.FromHours(24).TotalMilliseconds;
            _logRetentionTimer.Tick += LogRetentionTimer_Tick;
            _logRetentionTimer.Start();
        }

        private void LogRetentionTimer_Tick(object sender, EventArgs e)
        {
            try
            {
                CleanupOldLogs(_settingsDb.GetLogRetentionDays());
                AuditStore.Cleanup(AuditStore.RetentionDays);
            }
            catch (Exception ex)
            {
                Logger.Error("LogRetention error", ex);
            }
        }

        private static void CleanupOldLogs(int days)
        {
            if (days <= 0)
                return;

            int deleted = Logger.CleanupOldLogs(DataDirectory.LogsPath, days);
            if (deleted > 0)
                Logger.Info($"Логи: удалено {deleted} файлов старше {days} дн.");
        }

        /// <summary>
        /// Запускает периодическую синхронизацию сотрудников.
        /// ИЗМЕНЕНО (P0.5): интервал берётся из settings.db (SyncMinutes).
        /// Значение &lt;= 0 отключает периодическую синхронизацию — остаётся только стартовая.
        /// </summary>
        private void StartSyncTimer(int minutes)
        {
            if (minutes <= 0)
            {
                _syncTimer.Stop();
                Logger.Info("SychroInnerDB: периодическая синхронизация отключена (SyncMinutes <= 0)");
                return;
            }

            const int maxMinutes = 24 * 60;
            int intervalMinutes = Math.Min(minutes, maxMinutes);

            _syncTimer.Interval = intervalMinutes * 60 * 1000;
            _syncTimer.Start();

            Logger.Info($"SychroInnerDB: периодическая синхронизация каждые {intervalMinutes} мин");
        }

        private async void SyncTimer_Tick(object sender, EventArgs e)
        {
            try
            {
                await SychroInnerDBAsync(_cts.Token);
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

        private async Task SystemInfoAsync(CancellationToken token)
        {
            string result = await requestInner.GetSystemInfo(token);
            if (token.IsCancellationRequested) return;
            toolStripStatusLabel1.Text = result;

            UpdateAlcoStatus();
        }

        /// <summary>
        /// Синхронизирует часы алкотестера по API (getTime/setTime) при старте и раз в сутки.
        /// </summary>
        private void StartClockSync(CancellationToken token)
        {
            _clockSyncTimer.Tick += ClockSyncTimer_Tick;

            if (!_settingsDb.GetSyncDeviceClock())
            {
                Logger.Info("Часы устройства: синхронизация отключена настройкой");
                return;
            }

            _clockSyncTimer.Interval = (int)ClockSyncNormalInterval.TotalMilliseconds;
            _clockSyncTimer.Start();

            _ = SyncAlcoClockAsync(token);
        }

        private void SetClockSyncRetry()
        {
            _clockSyncTimer.Interval = (int)ClockSyncRetryInterval.TotalMilliseconds;
        }

        private void SetClockSyncNormal()
        {
            _clockSyncTimer.Interval = (int)ClockSyncNormalInterval.TotalMilliseconds;
        }

        private async void ClockSyncTimer_Tick(object sender, EventArgs e)
        {
            try
            {
                await SyncAlcoClockAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Error("ClockSyncTimer error", ex);
            }
        }

        private async Task SyncAlcoClockAsync(CancellationToken token)
        {
            if (Interlocked.Exchange(ref _clockSyncBusy, 1) != 0)
                return;

            try
            {
                if (!_settingsDb.GetSyncDeviceClock())
                {
                    _clockSyncTimer.Stop();
                    Logger.Info("Часы устройства: синхронизация отключена настройкой");
                    return;
                }

                token.ThrowIfCancellationRequested();

                AlcoDeviceContext[] devices = _alcoDevices.ToArray();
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
                Logger.Warning($"Часы устройства: ошибка синхронизации: {ex.Message}; повтор через 10 мин");
            }
            finally
            {
                Interlocked.Exchange(ref _clockSyncBusy, 0);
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
                               $"{ex.Message}; повтор через 10 мин");
                return true;
            }
        }

        /// <summary>
        /// Запускает опрос устройства с чекпоинтом, повторами getLog и догонкой
        /// пропущенных записей (P2.5).
        /// </summary>
        private void StartPolling(CancellationToken token)
        {
            if (_alcoDevices.Count == 0)
            {
                Logger.Warning("Алкотестеры не настроены: опрос не запущен");
                return;
            }

            foreach (AlcoDeviceContext device in _alcoDevices)
            {
                AlcoDeviceContext context = device;
                context.Cts = CancellationTokenSource.CreateLinkedTokenSource(token);

                var polling = new AlcoPollingService(
                    (request, ct) => context.Reader.GetRequestCmd(request, ct),
                    () => _settingsDb.GetAlcoDeviceCheckpoint(context.IpAddress),
                    value => _settingsDb.SetAlcoDeviceCheckpoint(context.IpAddress, value),
                    (result, ct) => ProcessRecordAsync(result, context, ct),
                    (ms, ct) => Task.Delay(ms, ct),
                    info: message => Logger.Info($"[{context.IpAddress}] {message}"),
                    warning: message => Logger.Warning($"[{context.IpAddress}] {message}"),
                    health: (connected, failures) =>
                        ReportAlcoHealth(context.IpAddress, connected, failures));

                _ = polling.RunAsync(context.Cts.Token);
            }
        }

        private void StopAlcoDevices()
        {
            foreach (AlcoDeviceContext device in _alcoDevices)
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

            _alcoDevices.Clear();
        }

        private void RestartAlcoDevices()
        {
            if (_exitRequested)
                return;

            StopAlcoDevices();

            foreach (AlcoDeviceSetting device in _settingsDb.GetAlcoDevices())
            {
                _alcoDevices.Add(new AlcoDeviceContext
                {
                    IpAddress = device.IpAddress,
                    Name = device.Name,
                    Reader = new RequestAlcoReader(device.IpAddress)
                });
            }

            UpdateAlcoStatus();
            StartPolling(_cts.Token);
            SyncWatchdogDeviceList();

            Logger.Info($"Алкотестеры: опрос перезапущен, устройств: {_alcoDevices.Count}");
        }

        private void UpdateAlcoStatus()
        {
            UpdateConnectionStatus();
        }

        private void StartWatchdog(CancellationToken token)
        {
            _watchdogTimer.Interval = 30000;
            _watchdogTimer.Tick += WatchdogTimer_Tick;
            _watchdogTimer.Start();

            _ = CheckInnerageAsync(token);
        }

        private async void WatchdogTimer_Tick(object sender, EventArgs e)
        {
            try
            {
                await CheckInnerageAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Error("Watchdog timer error", ex);
            }
        }

        private async Task CheckInnerageAsync(CancellationToken token)
        {
            if (Interlocked.Exchange(ref _watchdogBusy, 1) != 0)
                return;

            try
            {
                token.ThrowIfCancellationRequested();
                string error = await requestInner.CheckAvailabilityAsync(token);
                UpdateInnerageHealth(error == null, error);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                UpdateInnerageHealth(false, ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _watchdogBusy, 0);
            }
        }

        private void UpdateInnerageHealth(bool online, string error)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(() => UpdateInnerageHealth(online, error))); }
                catch { }
                return;
            }

            if (online)
            {
                bool wasOffline = _innerageOnline == false;
                _innerageOnline = true;
                _innerageFailures = 0;
                _innerageError = null;

                if (wasOffline)
                {
                    Logger.Info("Watchdog: Innerage восстановлен");
                    NotifyWatchdog("Связь с Innerage восстановлена.", false);
                }
            }
            else
            {
                _innerageFailures++;
                _innerageError = error;

                if (_innerageFailures >= 3 && _innerageOnline != false)
                {
                    _innerageOnline = false;
                    Logger.Warning($"Watchdog: Innerage недоступен " +
                                   $"({_innerageFailures} проверки подряд): {error}");
                    NotifyWatchdog("Нет связи с Innerage. Проверьте сеть и настройки.", true);
                }
            }

            UpdateConnectionStatus();
        }

        private void ReportAlcoHealth(string ipAddress, bool connected, int failures)
        {
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(() => ReportAlcoHealth(ipAddress, connected, failures))); }
                catch { }
                return;
            }

            if (!_alcoDevices.Exists(d =>
                    string.Equals(d.IpAddress, ipAddress, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            _alcoFailures[ipAddress] = failures;
            bool known = _alcoOnline.TryGetValue(ipAddress, out bool wasOnline);

            if (connected)
            {
                if (known && !wasOnline)
                {
                    Logger.Info($"Watchdog: алкотестер {ipAddress} восстановлен");
                    NotifyWatchdog($"Связь с алкотестером {ipAddress} восстановлена.", false);
                }

                _alcoOnline[ipAddress] = true;
            }
            else if (failures >= 3)
            {
                if (!known || wasOnline)
                {
                    Logger.Warning($"Watchdog: алкотестер {ipAddress} не отвечает " +
                                   $"({failures} ошибок подряд)");
                    NotifyWatchdog($"Нет связи с алкотестером {ipAddress}.", true);
                }

                _alcoOnline[ipAddress] = false;
            }

            UpdateConnectionStatus();
        }

        private void SyncWatchdogDeviceList()
        {
            var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (AlcoDeviceContext device in _alcoDevices)
                current.Add(device.IpAddress);

            var stale = new List<string>();
            foreach (string ip in _alcoOnline.Keys)
            {
                if (!current.Contains(ip))
                    stale.Add(ip);
            }

            foreach (string ip in stale)
            {
                _alcoOnline.Remove(ip);
                _alcoFailures.Remove(ip);
            }

            UpdateConnectionStatus();
        }

        private void UpdateConnectionStatus()
        {
            if (IsDisposed)
                return;

            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(UpdateConnectionStatus)); }
                catch { }
                return;
            }

            Color green = Color.FromArgb(198, 239, 206);
            Color red = Color.FromArgb(255, 199, 206);
            Color orange = Color.FromArgb(255, 235, 156);

            if (toolStripStatusLabel1 != null)
            {
                if (_innerageOnline == true)
                {
                    toolStripStatusLabel1.Text = "Innerage: OK";
                    toolStripStatusLabel1.BackColor = green;
                    toolStripStatusLabel1.ToolTipText = "Связь с Innerage есть";
                }
                else if (_innerageOnline == false)
                {
                    toolStripStatusLabel1.Text = "Innerage: нет связи";
                    toolStripStatusLabel1.BackColor = red;
                    toolStripStatusLabel1.ToolTipText =
                        _innerageError ?? "Нет связи с Innerage";
                }
                else
                {
                    toolStripStatusLabel1.Text = "Innerage: проверка...";
                    toolStripStatusLabel1.BackColor = orange;
                    toolStripStatusLabel1.ToolTipText = "Идёт проверка связи";
                }
            }

            if (toolStripStatusLabel2 != null)
            {
                int total = _alcoDevices.Count;
                int online = 0;
                int offline = 0;
                var details = new List<string>();

                foreach (AlcoDeviceContext device in _alcoDevices)
                {
                    string state;
                    if (!_alcoOnline.TryGetValue(device.IpAddress, out bool isOnline))
                    {
                        state = "проверка";
                    }
                    else if (isOnline)
                    {
                        state = "OK";
                        online++;
                    }
                    else
                    {
                        state = "нет связи";
                        offline++;
                    }

                    int failures = _alcoFailures.TryGetValue(device.IpAddress, out int count)
                        ? count
                        : 0;
                    details.Add(device.IpAddress + " — " + state +
                                (failures > 0 ? $" ({failures})" : string.Empty));
                }

                if (total == 0)
                {
                    toolStripStatusLabel2.Text = "Алкотестеры не настроены";
                    toolStripStatusLabel2.BackColor = red;
                }
                else if (online == total)
                {
                    toolStripStatusLabel2.Text = $"Алкотестеры: {online}/{total}";
                    toolStripStatusLabel2.BackColor = green;
                }
                else if (offline > 0)
                {
                    toolStripStatusLabel2.Text = $"Алкотестеры: {online}/{total} (нет: {offline})";
                    toolStripStatusLabel2.BackColor = offline == total ? red : orange;
                }
                else
                {
                    toolStripStatusLabel2.Text = $"Алкотестеры: проверка ({online}/{total})";
                    toolStripStatusLabel2.BackColor = orange;
                }

                toolStripStatusLabel2.ToolTipText = string.Join("\n", details);
            }
        }

        private void NotifyWatchdog(string message, bool error)
        {
            if (IsDisposed)
                return;

            _notifyIcon?.ShowBalloonTip(5000, "AlcoBarrier — связь", message,
                error ? ToolTipIcon.Warning : ToolTipIcon.Info);
        }

        /// <summary>Обработка одной записи getLog (замер или служебное событие).</summary>
        private async Task ProcessRecordAsync(string result, AlcoDeviceContext device,
            CancellationToken token)
        {
            string[] rows = await Task.Run(
                () => myJson.GetArrayResult(result, out _),
                token);

            if (rows[0] != null && rows[1] != null && rows[2] != null)
            {
                AddRowToGrid(rows, device.IpAddress);

                string memAddr = MyJson.GetMemAddr(result);
                bool inserted = await Task.Run(
                    () => logUsersStore.WriteRow(rows, memAddr, device.IpAddress), token);

                if (!inserted && !string.IsNullOrEmpty(memAddr))
                {
                    Logger.Info($"loguser: запись MemAddr={memAddr} ({device.IpAddress}) уже есть, " +
                                "дубль не записан");
                }

                // ИЗМЕНЕНО (пункт 4): «карта не передана» и «карта неизвестна» —
                // разные ситуации.
                if (rows[4] == null)
                {
                    LogCardNotReported();
                }
                else if (IsPositiveMeasurement(rows[2]))
                {
                    string[] data = await Task.Run(() => emploeyesDB.GetUserParam(rows[4]), token);
                    if (data != null)
                    {
                        // ИЗМЕНЕНО: любой результат больше 0.00 блокирует карту сразу,
                        // без ожидания blockdate.
                        bool blocked = await requestInner.BlockedUser(true,
                            data[0], data[2], data[3], token);

                        if (blocked)
                        {
                            int removed = await CancelEventsForCardAsync(data, token);
                            if (removed > 0)
                            {
                                Logger.Info($"Мгновенная блокировка: у карты {data[2]} " +
                                            $"удалено ожидающих событий: {removed}");
                            }
                        }
                        else
                        {
                            // Не удалось заблокировать сразу — оставляем задачу таймеру
                            // для повтора с backoff.
                            await RunEventsAsync(
                                () => events.WriteEvent(data, DateTime.Now),
                                token);
                            Logger.Warning($"Мгновенная блокировка карты {data[2]} не удалась, " +
                                           "задача оставлена для повтора");
                        }
                    }
                    else
                    {
                        Logger.Warning($"Unknown card: {rows[4]} ({device.IpAddress}, positive, no block)");
                    }
                }
                else if (IsZeroMeasurement(rows[2]))
                {
                    string[] data = await Task.Run(() => emploeyesDB.GetUserParam(rows[4]), token);
                    if (data != null)
                    {
                        // Замер 0.00: снимаем блокировку с карты текущего замера
                        // и удаляем её ожидающие события, чтобы таймер не заблокировал снова.
                        int removed = await CancelEventsForCardAsync(data, token);
                        if (removed > 0)
                        {
                            Logger.Info($"Замер 0.00: у карты {data[2]} удалено событий: {removed} " +
                                        $"({device.IpAddress})");
                        }

                        await requestInner.BlockedUser(false,
                            data[0], data[2], data[3], token);
                    }
                    else
                    {
                        Logger.Warning($"Unknown card: {rows[4]} ({device.IpAddress}, zero, no unblock)");
                    }
                }
            }
            else
            {
                // ДОБАВЛЕНО (P2.4): служебные события 9/10 — только строка в логе.
                LogDeviceEvent(result);
            }
        }

        private static bool IsZeroMeasurement(string formattedValue)
        {
            return TryGetPromille(formattedValue, out decimal value) && value == 0m;
        }

        private static bool IsPositiveMeasurement(string formattedValue)
        {
            return TryGetPromille(formattedValue, out decimal value) && value > 0m;
        }

        private static bool TryGetPromille(string formattedValue, out decimal value)
        {
            value = 0m;
            if (string.IsNullOrWhiteSpace(formattedValue))
                return false;

            int space = formattedValue.IndexOf(' ');
            string number = space > 0 ? formattedValue.Substring(0, space) : formattedValue;
            number = number.Replace(',', '.');

            return decimal.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private async Task<int> CancelEventsForCardAsync(string[] data, CancellationToken token)
        {
            return await RunEventsAsync(() =>
            {
                int removed = 0;
                foreach (string[] row in events.ReadEventList())
                {
                    if (string.Equals(row[1], data[1], StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(row[2], data[2], StringComparison.OrdinalIgnoreCase))
                    {
                        events.DeleteString(row[0]);
                        removed++;
                    }
                }

                return removed;
            }, token);
        }

        private void AddRowToGrid(string[] rows, string deviceIp)
        {
            if (InvokeRequired)
            {
                Invoke(new Action(() => AddRowToGrid(rows, deviceIp)));
                return;
            }

            EnsureDeviceColumn();
            dataGridView1.Rows.Add(rows[0], rows[1], rows[2], rows[3], rows[4], deviceIp);
            TrimGridRows();
        }

        private void EnsureDeviceColumn()
        {
            if (dataGridView1.Columns.Contains("Device"))
                return;

            dataGridView1.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "Device",
                HeaderText = "Устройство",
                FillWeight = 100
            });
        }

        /// <summary>
        /// ИЗМЕНЕНО (P1): в таблице окна держим только последние GridRowsLimit замеров
        /// (настройка в settings.db, по умолчанию 30). Данные в loguser не удаляются.
        /// </summary>
        private void TrimGridRows()
        {
            int limit = _gridRowsLimit > 0 ? _gridRowsLimit : SettingsDB.DefaultGridRowsLimit;
            while (dataGridView1.Rows.Count > limit)
                dataGridView1.Rows.RemoveAt(0);
        }

        // ИЗМЕНЕНО (пункт 4): устройство по умолчанию не записывает Wiegand-коды
        // в память событий, поэтому замер может прийти без номера карты. Это не ошибка
        // сопоставления («Unknown card»), а отсутствие данных от блока сопряжения.
        private void LogCardNotReported()
        {
            if (_cardNotReportedLogged) return;

            _cardNotReportedLogged = true;
            Logger.Warning("Алкотестер не передаёт код карты (WiegandLSB отсутствует или равен 0): " +
                           "замеры сохраняются, но привязать их к сотрудникам и выполнить блокировку нельзя. " +
                           "Проверьте, что блок сопряжения записывает Wiegand-коды в память событий " +
                           "(по умолчанию запись запрещена) и что считыватель подключён к Wiegand-входу.");
        }

        /// <summary>
        /// ДОБАВЛЕНО (P2.4): служебные события устройства 9 («Информация о карте доступа»)
        /// и 10 («Выход из измерения из-за прерванного выдоха») пишутся только в лог.
        /// В БД и в блокировку они не попадают.
        /// </summary>
        private void LogDeviceEvent(string json)
        {
            DeviceEvent deviceEvent = myJson.GetDeviceEvent(json);
            if (deviceEvent == null)
                return;

            if (deviceEvent.Code != "9" && deviceEvent.Code != "10")
                return;

            string description = deviceEvent.Description;
            if (string.IsNullOrWhiteSpace(description))
            {
                description = deviceEvent.Code == "9"
                    ? "информация о карте доступа"
                    : "выход из измерения из-за прерванного выдоха";
            }

            string card;
            if (string.IsNullOrEmpty(deviceEvent.CardNumber))
                card = "карта не передана";
            else if (string.IsNullOrEmpty(deviceEvent.EmployeeName))
                card = "карта " + deviceEvent.CardNumber;
            else
                card = $"карта {deviceEvent.CardNumber} ({deviceEvent.EmployeeName})";

            Logger.Info($"Устройство: событие {deviceEvent.Code} ({description}) " +
                        $"{deviceEvent.Date} {deviceEvent.Time}, {card}");
        }

        // ИЗМЕНЕНО (пункт 5): SQLite синхронный, поэтому операции с events
        // (ReadEventList, WriteEvent, DeleteString) выполняются в пуле потоков и
        // строго по одной. Раньше они вызывались прямо в UI-потоке и могли
        // подвешивать интерфейс, а таймер и цикл опроса работали с таблицей
        // одновременно.
        private async Task RunEventsAsync(Action action, CancellationToken token)
        {
            await _eventsLock.WaitAsync(token);
            try
            {
                await Task.Run(action, token);
            }
            finally
            {
                _eventsLock.Release();
            }
        }

        private async Task<T> RunEventsAsync<T>(Func<T> func, CancellationToken token)
        {
            await _eventsLock.WaitAsync(token);
            try
            {
                return await Task.Run(func, token);
            }
            finally
            {
                _eventsLock.Release();
            }
        }

        private async void timer1_Tick(object sender, EventArgs e)
        {
            if (Interlocked.CompareExchange(ref _timerBusy, 1, 0) != 0)
                return;

            try
            {
                DateTime now = DateTime.Now;
                HashSet<string> aliveIds = new HashSet<string>(StringComparer.Ordinal);

                // ИЗМЕНЕНО (пункт 5): чтение списка событий — в пуле потоков.
                List<string[]> scheduledEvents = await RunEventsAsync(() => events.ReadEventList(), _cts.Token);

                foreach (string[] s in scheduledEvents)
                {
                    if (_cts.IsCancellationRequested) return;

                    aliveIds.Add(s[0]);

                    // ИЗМЕНЕНО (P1): битая blockdate больше не обрывает весь проход таймера.
                    // Такая запись нерабочая: фиксируем в логе и удаляем, остальные события
                    // продолжают обрабатываться.
                    if (!DateTime.TryParse(s[6], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime blockTime))
                    {
                        Logger.Error($"events: некорректная blockdate '{s[6]}' у события id={s[0]}, запись удалена");
                        await RunEventsAsync(() => events.DeleteString(s[0]), _cts.Token);
                        _blockRetries.Remove(s[0]);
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
                    string[] fresh = await Task.Run(() => emploeyesDB.GetUserParam(s[1]), _cts.Token);
                    if (fresh == null)
                    {
                        Logger.Warning($"events: карта {s[1]} отсутствует в employees, " +
                                       $"блокировка события id={s[0]} невозможна — запись удалена");
                        await RunEventsAsync(() => events.DeleteString(s[0]), _cts.Token);
                        _blockRetries.Remove(s[0]);
                        continue;
                    }

                    if (await requestInner.BlockedUser(true,
                            fresh[0], fresh[2], fresh[3], _cts.Token))
                    {
                        // ИЗМЕНЕНО (пункт 5): удаление — тоже вне UI-потока и под семафором.
                        await RunEventsAsync(() => events.DeleteString(s[0]), _cts.Token);
                        _blockRetries.Remove(s[0]);
                    }
                    else
                    {
                        // Событие остаётся в events и будет повторено с нарастающей паузой.
                        ScheduleBlockRetry(s[0]);
                    }
                }

                PruneBlockRetries(aliveIds);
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
                Interlocked.Exchange(ref _timerBusy, 0);
            }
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
            return !_blockRetries.TryGetValue(id, out BlockRetryState state) || state.NextAttempt <= now;
        }

        private void ScheduleBlockRetry(string id)
        {
            if (!_blockRetries.TryGetValue(id, out BlockRetryState state))
            {
                state = new BlockRetryState();
                _blockRetries[id] = state;
            }

            state.Failures++;

            // Пауза 5, 10, 20, 40, 80, 160, 300, 300... секунд: не долбим недоступный
            // Innerage каждые 5 секунд и не заливаем лог одинаковыми предупреждениями.
            int delaySeconds = Math.Min(5 * (int)Math.Pow(2, Math.Min(state.Failures - 1, 6)), 300);
            state.NextAttempt = DateTime.Now.AddSeconds(delaySeconds);

            if (state.Failures == 1)
            {
                Logger.Warning($"Innerage: блокировка события id={id} не выполнена, событие оставлено в events, " +
                               $"повтор через {delaySeconds} с");
            }
        }

        private void PruneBlockRetries(HashSet<string> aliveIds)
        {
            if (_blockRetries.Count == 0) return;

            foreach (string id in _blockRetries.Keys.Where(k => !aliveIds.Contains(k)).ToList())
                _blockRetries.Remove(id);
        }

        private async Task SychroInnerDBAsync(CancellationToken token)
        {
            // ИЗМЕНЕНО (P0.5): синхронизация вызывается и из инициализации, и из таймера —
            // одновременно выполняется только одна, чтобы не дублировать ReplaceAll.
            if (Interlocked.CompareExchange(ref _syncBusy, 1, 0) != 0)
                return;

            Color orange = Color.FromArgb(255, 235, 156);
            Color green = Color.FromArgb(198, 239, 206);
            Color red = Color.FromArgb(255, 199, 206);
            Color idle = SystemColors.Control;

            SetSyncStatus("Синхронизация: идёт...", orange,
                $"Синхронизация сотрудников начата в {DateTime.Now:HH:mm}");

            try
            {
                // ИЗМЕНЕНО (этап 3): получаем список карт и атомарно заменяем таблицу
                // в рамках одной транзакции. Если связь оборвется на середине — база останется старой.
                UsersParseResult parsed = await requestInner.GetDictUsers(token);
                if (token.IsCancellationRequested)
                {
                    SetSyncStatus("Синхронизация: —", idle, "Синхронизация отменена");
                    return;
                }

                // ИЗМЕНЕНО (пункт 1): неудачный или пустой ответ Innerage больше не обнуляет employees.
                // ИЗМЕНЕНО (рефакторинг XmlHandler): различаем сетевую ошибку, неразобранный XML,
                // отсутствие ожидаемой структуры и честно пустой список карт — в каждом случае
                // база остаётся прежней, но в лог пишется своя причина.
                if (parsed == null)
                {
                    SetSyncStatus("Синхронизация: ошибка", red,
                        "Нет ответа от Innerage");
                    Logger.Error("SychroInnerDB: не удалось получить ответ от Innerage, " +
                                 "локальная база employees оставлена без изменений");
                    return;
                }

                if (!parsed.XmlParsed)
                {
                    SetSyncStatus("Синхронизация: ошибка", red,
                        "Ответ Innerage не разобран: " + (parsed.Error ?? "неизвестная ошибка"));
                    Logger.Error($"SychroInnerDB: ответ Innerage не разобран ({parsed.Error}), " +
                                 $"локальная база employees оставлена без изменений");
                    return;
                }

                if (!parsed.StructureFound)
                {
                    SetSyncStatus("Синхронизация: ошибка", red,
                        "В ответе Innerage нет ожидаемой структуры: " + (parsed.Warning ?? ""));
                    Logger.Warning($"SychroInnerDB: в ответе Innerage нет ожидаемой структуры ({parsed.Warning}), " +
                                   $"локальная база employees оставлена без изменений");
                    return;
                }

                if (parsed.Cards.Count == 0)
                {
                    SetSyncStatus("Синхронизация: ошибка", red,
                        "Innerage не вернул ни одной карты");
                    Logger.Warning($"SychroInnerDB: Innerage не вернул ни одной карты ({parsed.Warning}), " +
                                   $"локальная база employees оставлена без изменений");
                    return;
                }

                if (!string.IsNullOrEmpty(parsed.Warning))
                    Logger.Warning($"SychroInnerDB: {parsed.Warning}");

                await Task.Run(() => emploeyesDB.ReplaceAll(parsed.Cards), token);

                SetSyncStatus($"Синхронизация: OK {DateTime.Now:HH:mm} ({parsed.Cards.Count})", green,
                    $"Синхронизировано карт: {parsed.Cards.Count}");
                Logger.Info($"SychroInnerDB: employees синхронизирована, карт: {parsed.Cards.Count}");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                SetSyncStatus("Синхронизация: —", idle, "Синхронизация отменена");
                throw;
            }
            catch (Exception ex)
            {
                SetSyncStatus("Синхронизация: ошибка", red, ex.Message);
                throw;
            }
            finally
            {
                Interlocked.Exchange(ref _syncBusy, 0);
            }
        }

        // ---------- P1: трей, настройки, выход ----------

        private void InitializeTray()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Открыть", null, (s, e) => ShowFromTray());
            menu.Items.Add("Настройки...", null, (s, e) => OpenSettings());
            menu.Items.Add("Открыть папку с логами", null, (s, e) => OpenLogsFolder());
            menu.Items.Add("Журнал замеров", null, (s, e) => OpenLogUserForm());
            menu.Items.Add("Читать память алкотестера", null, (s, e) => OpenAlcoMemoryForm());
            menu.Items.Add("Сервис алкотестера...", null, (s, e) => OpenAlcoServiceForm());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Выход", null, (s, e) => ExitApplication());

            _notifyIcon = new NotifyIcon
            {
                Icon = Icon ?? SystemIcons.Application,
                Text = "AlcoBarrier — контроль трезвости",
                Visible = true,
                ContextMenuStrip = menu
            };
            _notifyIcon.DoubleClick += (s, e) => ShowFromTray();

            Resize += (s, e) =>
            {
                if (WindowState == FormWindowState.Minimized)
                    HideToTray();
            };
        }

        private void OpenLogsFolder()
        {
            try
            {
                string path = DataDirectory.LogsPath;
                Directory.CreateDirectory(path);

                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Logger.Error($"Не удалось открыть папку логов: {DataDirectory.LogsPath}", ex);
                MessageBox.Show(this,
                    "Не удалось открыть папку с логами:\n" + ex.Message,
                    "AlcoBarrier", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void OpenLogUserForm()
        {
            if (_logUserForm == null || _logUserForm.IsDisposed)
            {
                _logUserForm = new LogUserForm(logUsersStore);
                _logUserForm.FormClosed += (s, e) => _logUserForm = null;
                _logUserForm.Show();
            }
            else
            {
                if (_logUserForm.WindowState == FormWindowState.Minimized)
                    _logUserForm.WindowState = FormWindowState.Normal;

                _logUserForm.Activate();
            }
        }

        private void OpenAlcoMemoryForm()
        {
            if (_alcoMemoryForm == null || _alcoMemoryForm.IsDisposed)
            {
                List<AlcoDeviceSetting> devices = _settingsDb.GetAlcoDevices();
                if (devices.Count == 0)
                {
                    MessageBox.Show(this, "Алкотестеры не настроены.", "AlcoBarrier",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                _alcoMemoryForm = new AlcoMemoryForm(devices);
                _alcoMemoryForm.FormClosed += (s, e) => _alcoMemoryForm = null;
                _alcoMemoryForm.Show();
            }
            else
            {
                if (_alcoMemoryForm.WindowState == FormWindowState.Minimized)
                    _alcoMemoryForm.WindowState = FormWindowState.Normal;

                _alcoMemoryForm.Activate();
            }
        }

        private void OpenAlcoServiceForm()
        {
            if (_alcoServiceForm == null || _alcoServiceForm.IsDisposed)
            {
                List<AlcoDeviceSetting> devices = _settingsDb.GetAlcoDevices();
                if (devices.Count == 0)
                {
                    MessageBox.Show(this, "Алкотестеры не настроены.", "AlcoBarrier",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                _alcoServiceForm = new AlcoServiceForm(devices);
                _alcoServiceForm.FormClosed += (s, e) => _alcoServiceForm = null;
                _alcoServiceForm.Show();
            }
            else
            {
                if (_alcoServiceForm.WindowState == FormWindowState.Minimized)
                    _alcoServiceForm.WindowState = FormWindowState.Normal;

                _alcoServiceForm.Activate();
            }
        }

        private void ShowFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        private void HideToTray()
        {
            Hide();

            // Подсказка один раз за запуск: как выйти, а не искать процесс.
            if (_notifyIcon != null && !_trayHintShown)
            {
                _trayHintShown = true;
                _notifyIcon.ShowBalloonTip(5000, "AlcoBarrier",
                    "Свёрнуто в трей, контроль продолжается. " +
                    "Выход — правый клик по иконке → «Выход».",
                    ToolTipIcon.Info);
            }
        }

        private void ExitApplication()
        {
            _exitRequested = true;
            Close();
        }

        private void OpenSettings()
        {
            using (var form = new SettingsForm(_settingsDb))
            {
                if (form.ShowDialog(this) != DialogResult.OK)
                    return;

                ReloadRuntimeSettings();
            }
        }

        /// <summary>
        /// Перечитывает настройки после диалога: интервал синхронизации, лимит строк,
        /// срок хранения логов и автозапуск применяются сразу; смена каталога данных —
        /// после перезапуска.
        /// </summary>
        private void ReloadRuntimeSettings()
        {
            _gridRowsLimit = _settingsDb.GetGridRowsLimit();
            Autostart.Apply(_settingsDb.GetAutostart());

            _syncMinutes = _settingsDb.GetSyncMinutes();
            _syncTimer.Stop();
            StartSyncTimer(_syncMinutes);

            RestartAlcoDevices();

            if (_settingsDb.GetSyncDeviceClock())
            {
                _clockSyncTimer.Interval = (int)ClockSyncNormalInterval.TotalMilliseconds;
                if (!_clockSyncTimer.Enabled)
                    _clockSyncTimer.Start();

                _ = SyncAlcoClockAsync(_cts.Token);
            }
            else
            {
                _clockSyncTimer.Stop();
                Logger.Info("Часы устройства: синхронизация отключена настройкой");
            }

            string configuredPath = _settingsDb.GetDataPath();
            string effectivePath = string.IsNullOrWhiteSpace(configuredPath)
                ? DataDirectory.RootPath
                : Path.GetFullPath(configuredPath);

            if (!string.Equals(effectivePath, DataDirectory.DataPath, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this,
                    "Каталог данных изменён. Он будет использован после перезапуска приложения:\n" + effectivePath,
                    "AlcoBarrier", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            Logger.Info($"Настройки применены: sync={_syncMinutes}мин, " +
                        $"grid={_gridRowsLimit} строк");
        }

        private void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            Logger.Info($"FormClosing: reason={e.CloseReason}, exitRequested={_exitRequested}");

            // ИЗМЕНЕНО (P1): закрытие окна сворачивает приложение в трей, а не выключает
            // контроль. Выход — только через меню трея. Завершение работы Windows и
            // Application.Exit() пропускаем, иначе система не сможет закрыть приложение.
            bool canHide = !_exitRequested &&
                           e.CloseReason != CloseReason.WindowsShutDown &&
                           e.CloseReason != CloseReason.ApplicationExitCall &&
                           e.CloseReason != CloseReason.TaskManagerClosing;

            if (canHide)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }

            if (_logUserForm != null)
            {
                _logUserForm.Close();
                _logUserForm = null;
            }

            if (_alcoMemoryForm != null)
            {
                _alcoMemoryForm.Close();
                _alcoMemoryForm = null;
            }

            if (_alcoServiceForm != null)
            {
                _alcoServiceForm.Close();
                _alcoServiceForm = null;
            }

            _syncTimer.Stop();
            _syncTimer.Dispose();
            _logRetentionTimer.Stop();
            _logRetentionTimer.Dispose();
            _clockSyncTimer.Stop();
            _clockSyncTimer.Dispose();
            _watchdogTimer.Stop();
            _watchdogTimer.Dispose();

            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }

            _cts.Cancel();
            StopAlcoDevices();

            requestInner?.Dispose();
        }
    }
}