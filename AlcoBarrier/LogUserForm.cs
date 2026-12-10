using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AlcoBarrier
{
    /// <summary>
    /// Окно просмотра loguser: выбор месяца/архива и дня, экспорт выборки в CSV.
    /// Данные читаются в фоне, чтобы не подвешивать интерфейс.
    /// </summary>
    internal sealed class LogUserForm : Form
    {
        private readonly LogUsersStore _store;

        private readonly DataGridView _grid = new DataGridView();
        private readonly Label _status = new Label();
        private readonly Button _refresh = new Button { Text = "Обновить", Width = 100, Height = 28 };
        private readonly Button _export = new Button { Text = "Экспорт CSV", Width = 110, Height = 28 };
        private readonly ComboBox _monthCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 110
        };
        private readonly ComboBox _dayCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 130
        };

        private List<string[]> _currentRows = new List<string[]>();
        private bool _loading;
        private bool _suppressFilterEvents;

        public LogUserForm(LogUsersStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));

            Text = "Журнал замеров (loguser)";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1040, 560);
            MinimumSize = new Size(820, 380);
            ShowInTaskbar = true;
            KeyPreview = true;

            BuildLayout();
            LoadMonths();

            Shown += async (s, e) => await RefreshAsync(true);
            _refresh.Click += async (s, e) => await RefreshAsync(true);
            _export.Click += (s, e) => ExportCsv();

            _monthCombo.SelectedIndexChanged += async (s, e) =>
            {
                if (!_suppressFilterEvents)
                    await RefreshAsync(true);
            };
            _dayCombo.SelectedIndexChanged += async (s, e) =>
            {
                if (!_suppressFilterEvents)
                    await RefreshAsync(false);
            };

            KeyDown += async (s, e) =>
            {
                if (e.KeyCode == Keys.F5)
                {
                    e.Handled = true;
                    await RefreshAsync(true);
                }
            };
        }

        private void BuildLayout()
        {
            var toolbar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 42,
                Padding = new Padding(8, 6, 8, 6),
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false
            };

            toolbar.Controls.Add(new Label { Text = "Месяц:", AutoSize = true, Margin = new Padding(3, 7, 3, 3) });
            toolbar.Controls.Add(_monthCombo);
            toolbar.Controls.Add(new Label { Text = "День:", AutoSize = true, Margin = new Padding(12, 7, 3, 3) });
            toolbar.Controls.Add(_dayCombo);
            toolbar.Controls.Add(_refresh);
            toolbar.Controls.Add(_export);

            _status.AutoSize = true;
            _status.Margin = new Padding(12, 7, 3, 3);
            _status.ForeColor = SystemColors.GrayText;
            toolbar.Controls.Add(_status);

            _grid.Dock = DockStyle.Fill;
            _grid.ReadOnly = true;
            _grid.AllowUserToAddRows = false;
            _grid.AllowUserToDeleteRows = false;
            _grid.AllowUserToResizeRows = false;
            _grid.RowHeadersVisible = false;
            _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.MultiSelect = false;
            _grid.AutoGenerateColumns = false;
            _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            _grid.BackgroundColor = SystemColors.Window;

            AddColumn("date", "Дата", 90);
            AddColumn("time", "Время", 80);
            AddColumn("promille", "Промилле", 100);
            AddColumn("user", "Сотрудник", 240);
            AddColumn("cardnum", "Карта", 140);
            AddColumn("memaddr", "MemAddr", 90);
            AddColumn("device", "Устройство", 120);

            Controls.Add(_grid);
            Controls.Add(toolbar);
        }

        private void AddColumn(string name, string header, int fillWeight)
        {
            _grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = name,
                HeaderText = header,
                FillWeight = fillWeight,
                SortMode = DataGridViewColumnSortMode.Automatic
            });
        }

        private void LoadMonths()
        {
            _suppressFilterEvents = true;
            _monthCombo.Items.Clear();

            List<string> months = _store.GetAvailableMonths();
            foreach (string month in months)
                _monthCombo.Items.Add(month);

            if (_monthCombo.Items.Count > 0)
                _monthCombo.SelectedIndex = 0;

            _suppressFilterEvents = false;
        }

        private async Task RefreshAsync(bool reloadDays)
        {
            if (_loading)
                return;

            string month = _monthCombo.SelectedItem as string;
            if (string.IsNullOrWhiteSpace(month))
                return;

            _loading = true;
            _refresh.Enabled = false;
            _export.Enabled = false;
            _monthCombo.Enabled = false;
            _dayCombo.Enabled = false;
            _status.Text = "Загрузка...";

            try
            {
                if (reloadDays)
                {
                    List<string> days = await Task.Run(() => _store.ReadDays(month));
                    if (IsDisposed)
                        return;

                    string previous = _dayCombo.SelectedIndex > 0
                        ? _dayCombo.SelectedItem?.ToString()
                        : null;

                    _suppressFilterEvents = true;
                    _dayCombo.Items.Clear();
                    _dayCombo.Items.Add("Все дни");
                    foreach (string day in days)
                        _dayCombo.Items.Add(day);

                    int selected = 0;
                    if (!string.IsNullOrEmpty(previous))
                    {
                        int index = _dayCombo.Items.IndexOf(previous);
                        if (index >= 0)
                            selected = index;
                    }

                    _dayCombo.SelectedIndex = selected;
                    _suppressFilterEvents = false;
                }

                string selectedDay = _dayCombo.SelectedIndex > 0
                    ? _dayCombo.SelectedItem?.ToString()
                    : null;

                List<string[]> rows = await Task.Run(() => _store.ReadRows(month, selectedDay));
                if (IsDisposed)
                    return;

                _currentRows = rows;
                BindRows(rows);

                _status.Text = $"Записей: {rows.Count} · loguser-{month}.db" +
                               (string.IsNullOrEmpty(selectedDay) ? string.Empty : " · " + selectedDay);
            }
            catch (Exception ex)
            {
                Logger.Error("Журнал loguser: не удалось прочитать записи", ex);
                if (!IsDisposed)
                {
                    _currentRows = new List<string[]>();
                    _grid.Rows.Clear();
                    _status.Text = "Ошибка чтения журнала";
                    MessageBox.Show(this,
                        "Не удалось прочитать журнал замеров:\n" + ex.Message,
                        "AlcoBarrier", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            finally
            {
                _loading = false;
                if (!IsDisposed)
                {
                    _refresh.Enabled = true;
                    _export.Enabled = true;
                    _monthCombo.Enabled = true;
                    _dayCombo.Enabled = true;
                }
            }
        }

        private void BindRows(List<string[]> rows)
        {
            _grid.SuspendLayout();
            _grid.Rows.Clear();

            foreach (string[] row in rows)
            {
                _grid.Rows.Add(
                    row.Length > 0 ? row[0] : string.Empty,
                    row.Length > 1 ? row[1] : string.Empty,
                    row.Length > 2 ? row[2] : string.Empty,
                    row.Length > 3 ? row[3] ?? string.Empty : string.Empty,
                    row.Length > 4 ? row[4] ?? string.Empty : string.Empty,
                    row.Length > 5 ? row[5] ?? string.Empty : string.Empty,
                    row.Length > 6 ? row[6] ?? string.Empty : string.Empty);
            }

            _grid.ResumeLayout();
        }

        private void ExportCsv()
        {
            if (_currentRows.Count == 0)
            {
                MessageBox.Show(this, "Нет записей для экспорта.", "AlcoBarrier",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string month = _monthCombo.SelectedItem as string ?? "loguser";
            string day = _dayCombo.SelectedIndex > 0
                ? _dayCombo.SelectedItem?.ToString()
                : null;

            using (var dialog = new SaveFileDialog
            {
                Title = "Экспорт журнала замеров",
                Filter = "CSV (разделитель ;) (*.csv)|*.csv|Все файлы (*.*)|*.*",
                DefaultExt = "csv",
                AddExtension = true,
                FileName = "loguser-" + month +
                           (string.IsNullOrEmpty(day) ? "-all" : "-" + day) + ".csv",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                    return;

                try
                {
                    var builder = new StringBuilder();
                    builder.AppendLine("Дата;Время;Промилле;Сотрудник;Карта;MemAddr;Устройство");

                    foreach (string[] row in _currentRows)
                    {
                        builder.AppendLine(string.Join(";",
                            Csv(row.Length > 0 ? row[0] : string.Empty),
                            Csv(row.Length > 1 ? row[1] : string.Empty),
                            Csv(row.Length > 2 ? row[2] : string.Empty),
                            Csv(row.Length > 3 ? row[3] : string.Empty),
                            Csv(row.Length > 4 ? row[4] : string.Empty),
                            Csv(row.Length > 5 ? row[5] : string.Empty),
                            Csv(row.Length > 6 ? row[6] : string.Empty)));
                    }

                    File.WriteAllText(dialog.FileName, builder.ToString(), new UTF8Encoding(true));
                    _status.Text = $"Экспортировано записей: {_currentRows.Count}";
                    Logger.Info($"Журнал loguser: экспортировано {_currentRows.Count} записей в {dialog.FileName}");
                }
                catch (Exception ex)
                {
                    Logger.Error("Журнал loguser: не удалось экспортировать CSV", ex);
                    MessageBox.Show(this,
                        "Не удалось сохранить файл:\n" + ex.Message,
                        "AlcoBarrier", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private static string Csv(string value)
        {
            value = value ?? string.Empty;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}
