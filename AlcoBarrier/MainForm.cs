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

        private int _gridRowsLimit = SettingsDB.DefaultGridRowsLimit;
        private SettingsDB _settingsDb;
        private EmployeeSyncService _employeeSyncService;
        private LogRetentionService _logRetentionService;
        private EventQueue _eventQueue;
        private MeasurementProcessor _measurementProcessor;
        private BlockRetryScheduler _blockRetryScheduler;
        private DeviceHealthMonitor _deviceHealthMonitor;
        private AlcoDevicePool _alcoDevicePool;
        private ClockSyncService _clockSyncService;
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

        private void EmployeeSyncService_StatusChanged(object sender, EmployeeSyncStatusEventArgs e)
        {
            Color orange = Color.FromArgb(255, 235, 156);
            Color green = Color.FromArgb(198, 239, 206);
            Color red = Color.FromArgb(255, 199, 206);
            Color idle = SystemColors.Control;

            switch (e.Kind)
            {
                case EmployeeSyncStatusKind.Running:
                    SetSyncStatus("Синхронизация: идёт...", orange,
                        $"Синхронизация сотрудников начата в {e.Timestamp:HH:mm}");
                    break;
                case EmployeeSyncStatusKind.Canceled:
                    SetSyncStatus("Синхронизация: —", idle, "Синхронизация отменена");
                    break;
                case EmployeeSyncStatusKind.NoResponse:
                    SetSyncStatus("Синхронизация: ошибка", red, "Нет ответа от Innerage");
                    break;
                case EmployeeSyncStatusKind.XmlParseError:
                    SetSyncStatus("Синхронизация: ошибка", red,
                        "Ответ Innerage не разобран: " + (e.Error ?? "неизвестная ошибка"));
                    break;
                case EmployeeSyncStatusKind.StructureMissing:
                    SetSyncStatus("Синхронизация: ошибка", red,
                        "В ответе Innerage нет ожидаемой структуры: " + (e.Error ?? ""));
                    break;
                case EmployeeSyncStatusKind.EmptyCards:
                    SetSyncStatus("Синхронизация: ошибка", red,
                        "Innerage не вернул ни одной карты");
                    break;
                case EmployeeSyncStatusKind.Success:
                    SetSyncStatus($"Синхронизация: OK {e.Timestamp:HH:mm} ({e.CardCount})", green,
                        $"Синхронизировано карт: {e.CardCount}");
                    break;
                case EmployeeSyncStatusKind.Failed:
                    SetSyncStatus("Синхронизация: ошибка", red, e.Error);
                    break;
            }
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
            _logRetentionService = new LogRetentionService(_settingsDb, DataDirectory.LogsPath);
            _logRetentionService.Start();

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
            _employeeSyncService = new EmployeeSyncService(requestInner, emploeyesDB);
            _employeeSyncService.StatusChanged += EmployeeSyncService_StatusChanged;

            // ДОБАВЛЕНО (P2.4): MyJson ищет карты в employees.db каталога данных,
            // а не в текущем рабочем каталоге процесса.
            myJson = new MyJson(DataDirectory.DataPath);

            _eventQueue = new EventQueue(events);
            _measurementProcessor = new MeasurementProcessor(myJson, logUsersStore, emploeyesDB,
                requestInner, _eventQueue);
            _measurementProcessor.MeasurementReceived += MeasurementProcessor_MeasurementReceived;
            _blockRetryScheduler = new BlockRetryScheduler(emploeyesDB, requestInner, _eventQueue);
            _blockRetryScheduler.Start(_cts.Token);

            _deviceHealthMonitor = new DeviceHealthMonitor(requestInner);
            _deviceHealthMonitor.HealthChanged += DeviceHealthMonitor_HealthChanged;
            _alcoDevicePool = new AlcoDevicePool(setDb, _measurementProcessor, _deviceHealthMonitor);
            _clockSyncService = new ClockSyncService(setDb,
                () => _alcoDevicePool.GetDeviceSnapshot());

            // ИЗМЕНЕНО: блокировка теперь мгновенная, BlockHour/BlockMinute не используются.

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
                _alcoDevicePool.StartPolling(token);
                _clockSyncService.Start(token);
                _deviceHealthMonitor.Start(token);
            }
        }

        private async Task SystemInfoAsync(CancellationToken token)
        {
            string result = await requestInner.GetSystemInfo(token);
            if (token.IsCancellationRequested) return;
            toolStripStatusLabel1.Text = result;

            UpdateConnectionStatus();
        }

        private void DeviceHealthMonitor_HealthChanged(object sender,
            ConnectionHealthChangedEventArgs e)
        {
            if (IsDisposed)
                return;

            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(() => HandleHealthChanged(e))); }
                catch { }
                return;
            }

            HandleHealthChanged(e);
        }

        private void HandleHealthChanged(ConnectionHealthChangedEventArgs e)
        {
            if (IsDisposed)
                return;

            if (!string.IsNullOrEmpty(e.NotificationMessage))
                NotifyWatchdog(e.NotificationMessage, e.NotificationIsError);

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
            ConnectionHealthSnapshot health = _deviceHealthMonitor.GetSnapshot();

            if (toolStripStatusLabel1 != null)
            {
                if (health.InnerageOnline == true)
                {
                    toolStripStatusLabel1.Text = "Innerage: OK";
                    toolStripStatusLabel1.BackColor = green;
                    toolStripStatusLabel1.ToolTipText = "Связь с Innerage есть";
                }
                else if (health.InnerageOnline == false)
                {
                    toolStripStatusLabel1.Text = "Innerage: нет связи";
                    toolStripStatusLabel1.BackColor = red;
                    toolStripStatusLabel1.ToolTipText =
                        health.InnerageError ?? "Нет связи с Innerage";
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
                int total = health.DeviceAddresses.Count;
                int online = 0;
                int offline = 0;
                var details = new List<string>();

                foreach (string address in health.DeviceAddresses)
                {
                    string state;
                    if (!health.TryGetAlcoOnline(address, out bool isOnline))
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

                    int failures = health.GetAlcoFailures(address);
                    details.Add(address + " — " + state +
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

        private void MeasurementProcessor_MeasurementReceived(object sender,
            MeasurementReceivedEventArgs e)
        {
            AddRowToGrid(new[] { e.Date, e.Time, e.Promille, e.Employee, e.CardCode }, e.DeviceIp);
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

            int syncMinutes = _settingsDb.GetSyncMinutes();
            _employeeSyncService.StartPeriodic(syncMinutes, _cts.Token);

            if (!_exitRequested)
                _alcoDevicePool.Restart(_cts.Token);

            _clockSyncService.ApplySettings(_cts.Token);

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

            Logger.Info($"Настройки применены: sync={syncMinutes}мин, " +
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

            _employeeSyncService?.Dispose();
            _logRetentionService?.Dispose();
            _blockRetryScheduler?.Dispose();
            _clockSyncService?.Dispose();
            _deviceHealthMonitor?.Dispose();

            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }

            _cts.Cancel();
            _alcoDevicePool?.StopAll();

            requestInner?.Dispose();
        }
    }
}