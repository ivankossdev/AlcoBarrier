using System;
using System.Drawing;
using System.Globalization;
using System.IO;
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
        private readonly TextBox _auth = new TextBox { UseSystemPasswordChar = true };
        private readonly TextBox _key = new TextBox { UseSystemPasswordChar = true };
        private readonly TextBox _ipAlco = new TextBox();
        private readonly TextBox _blockHour = new TextBox();
        private readonly TextBox _blockMinute = new TextBox();
        private readonly TextBox _syncMinutes = new TextBox();
        private readonly TextBox _gridRows = new TextBox();
        private readonly TextBox _logRetentionDays = new TextBox();
        private readonly TextBox _dataPath = new TextBox();
        private readonly CheckBox _autostart = new CheckBox
        {
            Text = "Запускать при входе в систему",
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
            ClientSize = new Size(620, 460);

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
            AddRow(table, "Authorization:", _auth);
            AddRow(table, "API-KEY:", _key);
            AddRow(table, "IP алкотестера:", _ipAlco);
            AddRow(table, "Блокировка: часы:", _blockHour);
            AddRow(table, "Блокировка: минуты:", _blockMinute);
            AddRow(table, "Синхронизация, минуты (0 — только при старте):", _syncMinutes);
            AddRow(table, "Строк в таблице замеров:", _gridRows);
            AddRow(table, "Хранить логи, дней (0 — не удалять):", _logRetentionDays);
            AddRow(table, "Каталог данных (пусто — по умолчанию):", _dataPath);
            AddRow(table, string.Empty, _autostart);

            var hint = new Label
            {
                Text = "Каталог данных применяется после перезапуска приложения.",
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
                _auth.Text = inner.Length > 1 ? inner[1] ?? string.Empty : string.Empty;
                _key.Text = inner.Length > 2 ? inner[2] ?? string.Empty : string.Empty;
                _blockHour.Text = inner.Length > 3 ? inner[3] ?? "0" : "0";
                _blockMinute.Text = inner.Length > 4 ? inner[4] ?? "5" : "5";
            }

            string[] alco = _settings.GetSettingString(_settings.AlcoTable);
            _ipAlco.Text = alco != null && alco.Length > 0 ? alco[0] ?? string.Empty : string.Empty;

            _syncMinutes.Text = _settings.GetSyncMinutes().ToString(CultureInfo.InvariantCulture);
            _gridRows.Text = _settings.GetGridRowsLimit().ToString(CultureInfo.InvariantCulture);
            _logRetentionDays.Text = _settings.GetLogRetentionDays().ToString(CultureInfo.InvariantCulture);
            _dataPath.Text = _settings.GetDataPath();
            _autostart.Checked = _settings.GetAutostart();
        }

        private void Save_Click(object sender, EventArgs e)
        {
            string ipInner = _ipInner.Text.Trim();
            if (ipInner.Length == 0)
            {
                ShowError("Укажите IP Innerage.");
                return;
            }

            string ipAlco = _ipAlco.Text.Trim();
            if (ipAlco.Length == 0)
            {
                ShowError("Укажите IP алкотестера.");
                return;
            }

            if (!TryReadInt(_blockHour.Text, 0, 168, "часы блокировки", out int blockHour)) return;
            if (!TryReadInt(_blockMinute.Text, 0, 59, "минуты блокировки", out int blockMinute)) return;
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
                    _auth.Text.Trim(),
                    _key.Text.Trim(),
                    blockHour.ToString(CultureInfo.InvariantCulture),
                    blockMinute.ToString(CultureInfo.InvariantCulture),
                    syncMinutes.ToString(CultureInfo.InvariantCulture),
                    dataPath,
                    gridRows.ToString(CultureInfo.InvariantCulture),
                    _autostart.Checked ? "1" : "0",
                    logRetentionDays.ToString(CultureInfo.InvariantCulture));

                _settings.ReWriteSettingsAlco(_settings.AlcoTable, ipAlco);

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
