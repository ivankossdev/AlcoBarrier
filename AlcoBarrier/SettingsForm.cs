using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows.Forms;

namespace AlcoBarrier
{
    /// <summary>
    /// Диалог настроек.
    /// ДОБАВЛЕНО (P1): раньше настройки можно было менять только правкой SQLite.
    /// Значения хранятся в settings.db; каталог данных применяется после перезапуска.
    /// </summary>
    internal sealed class SettingsForm : Form
    {
        private readonly SettingsDB _settings;

        private readonly TextBox _ipInner = new TextBox();
        private readonly TextBox _login = new TextBox();
        private readonly TextBox _password = new TextBox { UseSystemPasswordChar = true };
        private readonly Label _authHint = new Label
        {
            AutoSize = true,
            ForeColor = System.Drawing.Color.Firebrick,
            Visible = false
        };
        private readonly TextBox _key = new TextBox { UseSystemPasswordChar = true };
        private readonly ListBox _alcoList = new ListBox { Height = 70, IntegralHeight = false };
        private readonly TextBox _alcoIp = new TextBox();
        private readonly TextBox _alcoName = new TextBox();
        private readonly Button _addAlco = new Button { Text = "Добавить", Width = 100, Height = 26 };
        private readonly Button _removeAlco = new Button { Text = "Удалить выбранный", Width = 150, Height = 26 };
        private readonly TextBox _syncMinutes = new TextBox();
        private readonly TextBox _gridRows = new TextBox();
        private readonly TextBox _logRetentionDays = new TextBox();
        private readonly TextBox _dataPath = new TextBox();
        private string _originalAuthorization = string.Empty;
        private bool _authorizationUnparsed;
        private readonly CheckBox _autostart = new CheckBox
        {
            Text = "Запускать при входе в систему",
            AutoSize = true
        };
        private readonly CheckBox _syncDeviceClock = new CheckBox
        {
            Text = "Синхронизировать время алкотестера",
            AutoSize = true
        };

        public SettingsForm(SettingsDB settings)
        {
            _settings = settings;

            BuildLayout();
            LoadValues();
        }

        private void BuildLayout()
        {
            Text = "Настройки AlcoBarrier";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(620, 610);

            var table = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 2,
                Padding = new Padding(12)
            };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            AddRow(table, "IP Innerage (host:port):", _ipInner);
            AddRow(table, "Логин:", _login);
            AddRow(table, "Пароль:", _password);
            AddRow(table, string.Empty, _authHint);
            AddRow(table, "API-KEY:", _key);
            AddRow(table, "Алкотестеры:", _alcoList);
            AddRow(table, "IP устройства:", _alcoIp);
            AddRow(table, "Имя (необязательно):", _alcoName);

            var alcoButtons = new FlowLayoutPanel
            {
                AutoSize = true,
                WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight
            };
            alcoButtons.Controls.Add(_addAlco);
            alcoButtons.Controls.Add(_removeAlco);
            AddRow(table, string.Empty, alcoButtons);

            _addAlco.Click += (s, e) => AddAlcoDevice();
            _removeAlco.Click += (s, e) => RemoveAlcoDevice();

            AddRow(table, "Синхронизация, минуты (0 — только при старте):", _syncMinutes);
            AddRow(table, "Строк в таблице замеров:", _gridRows);
            AddRow(table, "Хранить логи, дней (0 — не удалять):", _logRetentionDays);
            AddRow(table, "Каталог данных (пусто — по умолчанию):", _dataPath);
            AddRow(table, string.Empty, _syncDeviceClock);
            AddRow(table, string.Empty, _autostart);

            var hint = new Label
            {
                Text = "IP, логин, пароль и API-KEY Innerage, а также каталог данных " +
                       "применяются после перезапуска. Список алкотестеров — сразу после сохранения.",
                AutoSize = true,
                ForeColor = SystemColors.GrayText,
                Padding = new Padding(12, 0, 12, 0)
            };

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                FlowDirection = FlowDirection.RightToLeft,
                Height = 44,
                Padding = new Padding(10, 6, 10, 6)
            };

            var save = new Button { Text = "Сохранить", Width = 110, Height = 28 };
            var cancel = new Button { Text = "Отмена", Width = 110, Height = 28, DialogResult = DialogResult.Cancel };
            save.Click += Save_Click;

            buttons.Controls.Add(save);
            buttons.Controls.Add(cancel);

            Controls.Add(table);
            Controls.Add(hint);
            Controls.Add(buttons);

            AcceptButton = save;
            CancelButton = cancel;
        }

        private static void AddRow(TableLayoutPanel table, string label, Control control)
        {
            int row = table.RowCount;
            table.RowCount = row + 1;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            table.Controls.Add(new Label
            {
                Text = label,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(3, 8, 3, 3)
            }, 0, row);

            control.Dock = DockStyle.Fill;
            control.Margin = new Padding(3, 5, 3, 5);
            table.Controls.Add(control, 1, row);
        }

        private void LoadValues()
        {
            string[] inner = _settings.GetSettingString(_settings.InnerTable);
            if (inner != null)
            {
                _ipInner.Text = inner[0] ?? string.Empty;
                _originalAuthorization = inner.Length > 1 ? inner[1] ?? string.Empty : string.Empty;
                _key.Text = inner.Length > 2 ? inner[2] ?? string.Empty : string.Empty;
            }

            _login.Text = string.Empty;
            _password.Text = string.Empty;
            _authHint.Visible = false;
            _authorizationUnparsed = false;

            if (!string.IsNullOrWhiteSpace(_originalAuthorization))
            {
                if (BasicAuth.TryParseHeader(_originalAuthorization,
                        out string login, out string password))
                {
                    _login.Text = login;
                    _password.Text = password;
                }
                else
                {
                    _authorizationUnparsed = true;
                    _authHint.Text = "Текущий Authorization не удалось разобрать. " +
                                     "Введите логин и пароль (при пустых полях значение сохранится).";
                    _authHint.Visible = true;
                }
            }

            _alcoList.Items.Clear();
            foreach (AlcoDeviceSetting device in _settings.GetAlcoDevices())
                _alcoList.Items.Add(device);

            _syncMinutes.Text = _settings.GetSyncMinutes().ToString(CultureInfo.InvariantCulture);
            _gridRows.Text = _settings.GetGridRowsLimit().ToString(CultureInfo.InvariantCulture);
            _logRetentionDays.Text = _settings.GetLogRetentionDays().ToString(CultureInfo.InvariantCulture);
            _dataPath.Text = _settings.GetDataPath();
            _syncDeviceClock.Checked = _settings.GetSyncDeviceClock();
            _autostart.Checked = _settings.GetAutostart();
        }

        private void AddAlcoDevice()
        {
            string ip = _alcoIp.Text.Trim();
            if (!IPAddress.TryParse(ip, out IPAddress parsed) ||
                parsed.AddressFamily != AddressFamily.InterNetwork)
            {
                ShowError("Введите корректный IPv4-адрес алкотестера.");
                return;
            }

            foreach (object item in _alcoList.Items)
            {
                if (item is AlcoDeviceSetting existing &&
                    string.Equals(existing.IpAddress, ip, StringComparison.OrdinalIgnoreCase))
                {
                    ShowError("Такой IP уже добавлен.");
                    return;
                }
            }

            var device = new AlcoDeviceSetting
            {
                IpAddress = ip,
                Name = string.IsNullOrWhiteSpace(_alcoName.Text) ? null : _alcoName.Text.Trim()
            };

            _alcoList.Items.Add(device);
            _alcoList.SelectedIndex = _alcoList.Items.Count - 1;
            _alcoIp.Clear();
            _alcoName.Clear();
            _alcoIp.Focus();
        }

        private void RemoveAlcoDevice()
        {
            if (_alcoList.SelectedIndex < 0)
            {
                ShowError("Выберите алкотестер в списке.");
                return;
            }

            _alcoList.Items.RemoveAt(_alcoList.SelectedIndex);
        }

        private void Save_Click(object sender, EventArgs e)
        {
            string ipInner = _ipInner.Text.Trim();
            if (ipInner.Length == 0)
            {
                ShowError("Укажите IP Innerage.");
                return;
            }

            var alcoDevices = new List<AlcoDeviceSetting>();
            foreach (object item in _alcoList.Items)
            {
                if (item is AlcoDeviceSetting device)
                    alcoDevices.Add(device);
            }

            if (alcoDevices.Count == 0)
            {
                ShowError("Добавьте хотя бы один алкотестер.");
                return;
            }

            string login = _login.Text.Trim();
            string password = _password.Text;
            string authorization;

            if (login.Length == 0 && password.Length == 0)
            {
                // Неразобранное старое значение не теряем при сохранении других настроек.
                authorization = _authorizationUnparsed ? _originalAuthorization : string.Empty;
            }
            else
            {
                if (login.Length == 0 || password.Length == 0)
                {
                    ShowError("Укажите и логин, и пароль.");
                    return;
                }

                if (login.IndexOf(':') >= 0)
                {
                    ShowError("Логин не должен содержать двоеточие.");
                    return;
                }

                authorization = BasicAuth.BuildHeader(login, password);
            }

            if (!TryReadInt(_syncMinutes.Text, 0, 1440, "интервал синхронизации", out int syncMinutes)) return;
            if (!TryReadInt(_gridRows.Text, 1, 10000, "строк в таблице", out int gridRows)) return;
            if (!TryReadInt(_logRetentionDays.Text, 0, 3650, "хранение логов", out int logRetentionDays)) return;

            string dataPath = _dataPath.Text.Trim();
            if (dataPath.Length > 0)
            {
                try
                {
                    dataPath = Path.GetFullPath(dataPath);
                    Directory.CreateDirectory(dataPath);
                }
                catch (Exception ex)
                {
                    ShowError("Некорректный каталог данных: " + ex.Message);
                    return;
                }
            }

            try
            {
                _settings.ReWriteSettingsInner(
                    _settings.InnerTable,
                    ipInner,
                    authorization,
                    _key.Text.Trim(),
                    "0",
                    "0",
                    syncMinutes.ToString(CultureInfo.InvariantCulture),
                    dataPath,
                    gridRows.ToString(CultureInfo.InvariantCulture),
                    _autostart.Checked ? "1" : "0",
                    logRetentionDays.ToString(CultureInfo.InvariantCulture),
                    _syncDeviceClock.Checked ? "1" : "0");

                _settings.SaveAlcoDevices(alcoDevices);

                Autostart.Apply(_autostart.Checked);
                Logger.Info("Настройки сохранены из диалога");

                DialogResult = DialogResult.OK;
                Close();
            }
            catch (Exception ex)
            {
                Logger.Error("Не удалось сохранить настройки", ex);
                ShowError("Не удалось сохранить настройки: " + ex.Message);
            }
        }

        private bool TryReadInt(string text, int min, int max, string name, out int value)
        {
            if (!int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ||
                value < min || value > max)
            {
                ShowError($"Проверьте поле «{name}»: нужно целое число от {min} до {max}.");
                return false;
            }

            return true;
        }

        private void ShowError(string message)
        {
            MessageBox.Show(this, message, "Настройки", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
