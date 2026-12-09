using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AlcoBarrier
{
    /// <summary>
    /// Окно просмотра текущего месячного loguser. Открывается из меню в трее,
    /// данные читаются в фоне, чтобы не подвешивать интерфейс.
    /// </summary>
    internal sealed class LogUserForm : Form
    {
        private readonly LogUsersStore _store;

        private readonly DataGridView _grid = new DataGridView();
        private readonly Label _status = new Label();
        private readonly Button _refresh = new Button { Text = "Обновить", Width = 110, Height = 28 };
        private bool _loading;

        public LogUserForm(LogUsersStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));

            Text = "Журнал замеров (loguser)";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(940, 520);
            MinimumSize = new Size(700, 360);
            ShowInTaskbar = true;
            KeyPreview = true;

            BuildLayout();

            Shown += async (s, e) => await RefreshAsync();
            _refresh.Click += async (s, e) => await RefreshAsync();
            KeyDown += async (s, e) =>
            {
                if (e.KeyCode == Keys.F5)
                {
                    e.Handled = true;
                    await RefreshAsync();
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

            _status.AutoSize = true;
            _status.Margin = new Padding(12, 7, 3, 3);
            _status.ForeColor = SystemColors.GrayText;

            toolbar.Controls.Add(_refresh);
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

        private async Task RefreshAsync()
        {
            if (_loading)
                return;

            _loading = true;
            _refresh.Enabled = false;
            _status.Text = "Загрузка...";

            try
            {
                List<string[]> rows = await Task.Run(() => _store.ReadRows());
                if (IsDisposed)
                    return;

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
                        row.Length > 5 ? row[5] ?? string.Empty : string.Empty);
                }

                _grid.ResumeLayout();
                _status.Text = $"Записей: {rows.Count} · {_store.CurrentFileName}";
            }
            catch (Exception ex)
            {
                Logger.Error("Журнал loguser: не удалось прочитать записи", ex);
                if (!IsDisposed)
                {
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
                    _refresh.Enabled = true;
            }
        }
    }
}
