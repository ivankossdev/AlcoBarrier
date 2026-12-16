using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace AlcoBarrier
{
    public partial class MainForm : Form
    {
        private readonly AppHost _host;
        private int _gridRowsLimit = SettingsDB.DefaultGridRowsLimit;
        private NotifyIcon _notifyIcon;
        private bool _trayHintShown;
        private LogUserForm _logUserForm;
        private AlcoMemoryForm _alcoMemoryForm;
        private AlcoServiceForm _alcoServiceForm;
        private ToolStripStatusLabel _syncStatusLabel;
        private bool _exitRequested;

        /// <summary>
        /// Конструктор для конструктора форм Visual Studio. Рабочее приложение
        /// создаёт форму через <see cref="MainForm(AppHost)"/>.
        /// </summary>
        public MainForm()
        {
            InitializeComponent();
        }

        internal MainForm(AppHost host) : this()
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));

            InitializeSyncStatusIndicator();

            _gridRowsLimit = _host.GridRowsLimit;
            _host.EmployeeSyncStatusChanged += EmployeeSyncService_StatusChanged;
            _host.MeasurementReceived += MeasurementProcessor_MeasurementReceived;
            _host.HealthChanged += DeviceHealthMonitor_HealthChanged;
            _host.SystemInfoReceived += AppHost_SystemInfoReceived;

            this.FormClosing += MainForm_FormClosing;

            UpdateConnectionStatus();
            InitializeTray();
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

        private void AppHost_SystemInfoReceived(object sender, SystemInfoReceivedEventArgs e)
        {
            if (IsDisposed)
                return;

            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(() => AppHost_SystemInfoReceived(sender, e))); }
                catch { }
                return;
            }

            toolStripStatusLabel1.Text = e.Text;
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
            ConnectionHealthSnapshot health = _host.GetHealthSnapshot();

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
                _logUserForm = new LogUserForm(_host.LogUsersStore);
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
                List<AlcoDeviceSetting> devices = _host.SettingsDb.GetAlcoDevices();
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
                List<AlcoDeviceSetting> devices = _host.SettingsDb.GetAlcoDevices();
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
            using (var form = new SettingsForm(_host.SettingsDb))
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
            SettingsApplyResult result = _host.ApplySettings(!_exitRequested);
            _gridRowsLimit = result.GridRowsLimit;
            TrimGridRows();

            if (!string.IsNullOrEmpty(result.ChangedDataPath))
            {
                MessageBox.Show(this,
                    "Каталог данных изменён. Он будет использован после перезапуска приложения:\n" +
                    result.ChangedDataPath,
                    "AlcoBarrier", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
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

            _host.Shutdown();

            if (_notifyIcon != null)
            {
                _notifyIcon.Visible = false;
                _notifyIcon.Dispose();
                _notifyIcon = null;
            }
        }
    }
}