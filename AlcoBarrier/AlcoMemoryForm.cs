using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AlcoBarrier
{
    /// <summary>
    /// Постраничное чтение памяти алкотестера (getLogInf + getLog).
    /// Первая страница читается сразу, следующие — по кнопке.
    /// </summary>
    internal sealed class AlcoMemoryForm : Form
    {
        private const int PageSize = 100;

        private readonly IList<AlcoDeviceSetting> _devices;

        private readonly ComboBox _deviceCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 220
        };
        private readonly Button _read = new Button { Text = "Читать", Width = 90, Height = 28 };
        private readonly Button _prev = new Button { Text = "◀ Назад", Width = 90, Height = 28, Enabled = false };
        private readonly Button _next = new Button { Text = "Вперёд ▶", Width = 100, Height = 28, Enabled = false };
        private readonly Button _cancel = new Button { Text = "Отмена", Width = 80, Height = 28, Enabled = false };
        private readonly Button _export = new Button { Text = "Экспорт CSV", Width = 110, Height = 28, Enabled = false };
        private readonly Label _pageLabel = new Label { AutoSize = true, Margin = new Padding(12, 7, 3, 3) };
        private readonly Label _status = new Label { AutoSize = true, ForeColor = SystemColors.GrayText };
        private readonly DataGridView _grid = new DataGridView();

        private readonly SortedDictionary<int, List<AlcoMemoryRecord>> _pages =
            new SortedDictionary<int, List<AlcoMemoryRecord>>();
        private readonly Dictionary<int, ulong> _pageStart = new Dictionary<int, ulong>();

        private AlcoDeviceSetting _device;
        private RequestAlcoReader _reader;
        private CancellationTokenSource _pageCts;
        private ulong _firstAddress;
        private ulong _lastAddress;
        private int _totalRecords;
        private int _totalPages;
        private int _currentPage;
        private bool _busy;

        public AlcoMemoryForm(IList<AlcoDeviceSetting> devices)
        {
            _devices = devices ?? new List<AlcoDeviceSetting>();

            Text = "Чтение памяти алкотестера";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1100, 600);
            MinimumSize = new Size(850, 400);
            ShowInTaskbar = true;

            BuildLayout();

            foreach (AlcoDeviceSetting device in _devices)
                _deviceCombo.Items.Add(device);

            if (_deviceCombo.Items.Count > 0)
                _deviceCombo.SelectedIndex = 0;

            _read.Click += async (s, e) => await StartReadAsync();
            _prev.Click += async (s, e) => await GoToPageAsync(_currentPage - 1);
            _next.Click += async (s, e) => await GoToPageAsync(_currentPage + 1);
            _cancel.Click += (s, e) =>
            {
                try { _pageCts?.Cancel(); }
                catch (ObjectDisposedException) { }
            };
            _export.Click += (s, e) => ExportCsv();
            _deviceCombo.SelectedIndexChanged += (s, e) => ResetReading();

            FormClosing += (s, e) =>
            {
                _pageCts?.Cancel();
                _reader?.Dispose();
            };
        }

        private void BuildLayout()
        {
            var toolbar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 44,
                Padding = new Padding(8, 7, 8, 7),
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false
            };

            toolbar.Controls.Add(new Label
            {
                Text = "Алкотестер:",
                AutoSize = true,
                Margin = new Padding(3, 7, 3, 3)
            });
            toolbar.Controls.Add(_deviceCombo);
            toolbar.Controls.Add(_read);
            toolbar.Controls.Add(_prev);
            toolbar.Controls.Add(_next);
            toolbar.Controls.Add(_cancel);
            toolbar.Controls.Add(_export);
            toolbar.Controls.Add(_pageLabel);
            toolbar.Controls.Add(_status);
            _status.Margin = new Padding(8, 7, 3, 3);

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

            AddColumn("memaddr", "MemAddr", 65);
            AddColumn("date", "Дата", 90);
            AddColumn("time", "Время", 80);
            AddColumn("code", "Код", 55);
            AddColumn("description", "Описание", 260);
            AddColumn("result", "Результат", 80);
            AddColumn("unit", "Ед.", 55);
            AddColumn("wiegandlsb", "Wiegand LSB", 90);
            AddColumn("wiegandmsb", "Wiegand MSB", 90);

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

        private async Task StartReadAsync()
        {
            if (_busy)
                return;

            if (!(_deviceCombo.SelectedItem is AlcoDeviceSetting device))
            {
                MessageBox.Show(this, "Сначала выберите алкотестер.", "AlcoBarrier",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            ResetReading();
            _device = device;
            _reader = new RequestAlcoReader(device.IpAddress, TimeSpan.FromSeconds(30));

            BeginBusy();
            _pageCts = new CancellationTokenSource();
            CancellationToken token = _pageCts.Token;

            try
            {
                _status.Text = "Чтение информации о памяти...";
                string infoJson = await _reader.GetRequestCmd(
                    AlcoMemory.BuildGetLogInfCommand(), token);

                if (!AlcoMemory.TryParseLogInfo(infoJson,
                        out _firstAddress, out _lastAddress, out int quantity, out string infoError))
                {
                    throw new InvalidOperationException(
                        "Не удалось прочитать информацию о памяти: " + infoError);
                }

                _totalRecords = quantity > 0
                    ? quantity
                    : (int)Math.Min(int.MaxValue, _lastAddress - _firstAddress + 1);
                _totalPages = Math.Max(1, (_totalRecords + PageSize - 1) / PageSize);

                _pageStart[1] = _firstAddress;
                await LoadPageAsync(1, token);
                ShowPage(1);
            }
            catch (OperationCanceledException)
            {
                _status.Text = "Чтение отменено";
            }
            catch (Exception ex)
            {
                Logger.Error($"Память алкотестера {device.IpAddress}: ошибка чтения", ex);
                _status.Text = "Ошибка чтения памяти";
                MessageBox.Show(this,
                    "Не удалось прочитать память алкотестера:\n" + ex.Message,
                    "AlcoBarrier", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                _pageCts?.Dispose();
                _pageCts = null;
                EndBusy();
            }
        }

        private async Task GoToPageAsync(int page)
        {
            if (_busy || _reader == null)
                return;

            if (page < 1 || page > _totalPages)
                return;

            BeginBusy();
            _pageCts = new CancellationTokenSource();
            CancellationToken token = _pageCts.Token;

            try
            {
                await LoadPageAsync(page, token);
                ShowPage(page);
            }
            catch (OperationCanceledException)
            {
                _status.Text = "Чтение страницы отменено";
            }
            catch (Exception ex)
            {
                Logger.Error($"Память алкотестера: ошибка чтения страницы {page}", ex);
                _status.Text = "Ошибка чтения страницы";
                MessageBox.Show(this,
                    "Не удалось прочитать страницу памяти:\n" + ex.Message,
                    "AlcoBarrier", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                _pageCts?.Dispose();
                _pageCts = null;
                EndBusy();
            }
        }

        private async Task LoadPageAsync(int page, CancellationToken token)
        {
            if (_pages.ContainsKey(page))
                return;

            if (!_pageStart.TryGetValue(page, out ulong address))
                throw new InvalidOperationException("Неизвестно начало страницы.");

            _status.Text = $"Загрузка страницы {page} из {_totalPages}...";

            string json = await _reader.GetRequestCmd(
                AlcoMemory.BuildGetLogCommand(address, PageSize), token);
            List<AlcoMemoryRecord> records = AlcoMemory.ParseRecords(json);

            if (records.Count == 0)
                throw new InvalidOperationException("Устройство вернуло пустую страницу.");

            _pages[page] = records;

            if (ulong.TryParse(records[records.Count - 1].MemAddr,
                    NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out ulong lastAddress) && lastAddress >= address)
            {
                _pageStart[page + 1] = lastAddress + 1;
            }
        }

        private void ShowPage(int page)
        {
            if (!_pages.TryGetValue(page, out List<AlcoMemoryRecord> records))
                return;

            _currentPage = page;

            _grid.SuspendLayout();
            _grid.Rows.Clear();
            foreach (AlcoMemoryRecord record in records)
            {
                _grid.Rows.Add(
                    record.MemAddr ?? string.Empty,
                    record.Date ?? string.Empty,
                    record.Time ?? string.Empty,
                    record.Code ?? string.Empty,
                    record.Description ?? string.Empty,
                    record.Result ?? string.Empty,
                    record.Unit ?? string.Empty,
                    record.WiegandLsb ?? string.Empty,
                    record.WiegandMsb ?? string.Empty);
            }
            _grid.ResumeLayout();

            _pageLabel.Text = $"Стр. {page} из {_totalPages}";
            _status.Text = $"На странице записей: {records.Count}";
            _prev.Enabled = page > 1;
            _next.Enabled = page < _totalPages;
            _export.Enabled = true;
        }

        private void ResetReading()
        {
            if (_busy)
                return;

            _pageCts?.Cancel();
            _reader?.Dispose();
            _reader = null;
            _device = null;
            _pages.Clear();
            _pageStart.Clear();
            _totalRecords = 0;
            _totalPages = 0;
            _currentPage = 0;
            _grid.Rows.Clear();
            _pageLabel.Text = string.Empty;
            _status.Text = string.Empty;
            _prev.Enabled = false;
            _next.Enabled = false;
            _export.Enabled = false;
        }

        private void BeginBusy()
        {
            _busy = true;
            _read.Enabled = false;
            _prev.Enabled = false;
            _next.Enabled = false;
            _cancel.Enabled = true;
            _export.Enabled = false;
            _deviceCombo.Enabled = false;
        }

        private void EndBusy()
        {
            _busy = false;
            _read.Enabled = true;
            _cancel.Enabled = false;
            _deviceCombo.Enabled = true;
            _prev.Enabled = _currentPage > 1;
            _next.Enabled = _currentPage > 0 && _currentPage < _totalPages;
            _export.Enabled = _pages.Count > 0;
        }

        private void ExportCsv()
        {
            if (_pages.Count == 0)
            {
                MessageBox.Show(this, "Нет данных для экспорта.", "AlcoBarrier",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string ip = _device?.IpAddress ?? "device";

            using (var dialog = new SaveFileDialog
            {
                Title = "Экспорт памяти алкотестера",
                Filter = "CSV (разделитель ;) (*.csv)|*.csv|Все файлы (*.*)|*.*",
                DefaultExt = "csv",
                AddExtension = true,
                FileName = $"alco-memory-{ip}-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                    return;

                try
                {
                    var builder = new StringBuilder();
                    builder.AppendLine("MemAddr;Дата;Время;Код;Описание;Результат;Ед.;WiegandLSB;WiegandMSB");

                    int exported = 0;
                    foreach (KeyValuePair<int, List<AlcoMemoryRecord>> page in _pages)
                    {
                        foreach (AlcoMemoryRecord record in page.Value)
                        {
                            builder.AppendLine(string.Join(";",
                                Csv(record.MemAddr),
                                Csv(record.Date),
                                Csv(record.Time),
                                Csv(record.Code),
                                Csv(record.Description),
                                Csv(record.Result),
                                Csv(record.Unit),
                                Csv(record.WiegandLsb),
                                Csv(record.WiegandMsb)));
                            exported++;
                        }
                    }

                    File.WriteAllText(dialog.FileName, builder.ToString(), new UTF8Encoding(true));
                    _status.Text = $"Экспортировано записей: {exported} (страниц: {_pages.Count})";
                    Logger.Info($"Память алкотестера: экспортировано {exported} записей в {dialog.FileName}");
                }
                catch (Exception ex)
                {
                    Logger.Error("Память алкотестера: ошибка экспорта CSV", ex);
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
