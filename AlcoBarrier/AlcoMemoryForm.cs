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
    /// Полное чтение памяти выбранного алкотестера (getLogInf + getLog)
    /// с отображением всех записей и экспортом в CSV.
    /// </summary>
    internal sealed class AlcoMemoryForm : Form
    {
        private readonly IList<AlcoDeviceSetting> _devices;

        private readonly ComboBox _deviceCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 240
        };
        private readonly Button _read = new Button { Text = "Читать память", Width = 130, Height = 28 };
        private readonly Button _cancel = new Button { Text = "Отмена", Width = 90, Height = 28, Enabled = false };
        private readonly Button _export = new Button { Text = "Экспорт CSV", Width = 110, Height = 28, Enabled = false };
        private readonly Label _status = new Label { AutoSize = true, ForeColor = SystemColors.GrayText };
        private readonly DataGridView _grid = new DataGridView();

        private List<AlcoMemoryRecord> _records = new List<AlcoMemoryRecord>();
        private CancellationTokenSource _readCts;
        private bool _reading;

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

            _read.Click += async (s, e) => await ReadMemoryAsync();
            _cancel.Click += (s, e) => _readCts?.Cancel();
            _export.Click += (s, e) => ExportCsv();

            FormClosing += (s, e) => _readCts?.Cancel();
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
            toolbar.Controls.Add(_cancel);
            toolbar.Controls.Add(_export);
            toolbar.Controls.Add(_status);
            _status.Margin = new Padding(12, 7, 3, 3);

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

        private async Task ReadMemoryAsync()
        {
            if (_reading)
                return;

            if (!(_deviceCombo.SelectedItem is AlcoDeviceSetting device))
            {
                MessageBox.Show(this, "Сначала выберите алкотестер.", "AlcoBarrier",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _reading = true;
            _records = new List<AlcoMemoryRecord>();
            _readCts = new CancellationTokenSource();
            CancellationToken token = _readCts.Token;

            SetBusy(true);
            _grid.Rows.Clear();
            _status.Text = "Чтение памяти...";

            try
            {
                using (var reader = new RequestAlcoReader(device.IpAddress, TimeSpan.FromSeconds(30)))
                {
                    string infoJson = await reader.GetRequestCmd(
                        AlcoMemory.BuildGetLogInfCommand(), token);

                    if (!AlcoMemory.TryParseLogInfo(infoJson,
                            out ulong first, out ulong last, out int quantity, out string infoError))
                    {
                        throw new InvalidOperationException(
                            "Не удалось прочитать информацию о памяти: " + infoError);
                    }

                    int expected = quantity > 0
                        ? quantity
                        : (int)Math.Min(int.MaxValue, last - first + 1);

                    if (expected > 1000)
                    {
                        DialogResult confirmation = MessageBox.Show(this,
                            $"В памяти устройства {expected} записей.\n" +
                            "Чтение всех данных может занять несколько минут. Продолжить?",
                            "AlcoBarrier", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

                        if (confirmation != DialogResult.Yes)
                        {
                            _status.Text = "Чтение отменено";
                            return;
                        }
                    }

                    ulong address = first;
                    while (address <= last)
                    {
                        token.ThrowIfCancellationRequested();

                        int batch = (int)Math.Min((ulong)AlcoMemory.BatchSize, last - address + 1);
                        string chunkJson = await reader.GetRequestCmd(
                            AlcoMemory.BuildGetLogCommand(address, batch), token);

                        List<AlcoMemoryRecord> chunk = AlcoMemory.ParseRecords(chunkJson);
                        if (chunk.Count == 0)
                            break;

                        _records.AddRange(chunk);
                        _status.Text = $"Прочитано: {_records.Count} из {expected}";

                        if (!ulong.TryParse(chunk[chunk.Count - 1].MemAddr,
                                NumberStyles.Integer, CultureInfo.InvariantCulture,
                                out ulong lastAddress) || lastAddress < address)
                        {
                            break;
                        }

                        address = lastAddress + 1;
                    }
                }

                BindRecords();
                _status.Text = $"Прочитано записей: {_records.Count}";
                Logger.Info($"Память алкотестера {device.IpAddress}: прочитано записей {_records.Count}");
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed)
                {
                    BindRecords();
                    _status.Text = $"Чтение отменено, записей: {_records.Count}";
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Память алкотестера {device.IpAddress}: ошибка чтения", ex);
                if (!IsDisposed)
                {
                    BindRecords();
                    _status.Text = "Ошибка чтения памяти";
                    MessageBox.Show(this,
                        "Не удалось прочитать память алкотестера:\n" + ex.Message,
                        "AlcoBarrier", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            finally
            {
                _readCts?.Dispose();
                _readCts = null;
                _reading = false;

                if (!IsDisposed)
                {
                    SetBusy(false);
                    _export.Enabled = _records.Count > 0;
                }
            }
        }

        private void BindRecords()
        {
            if (IsDisposed)
                return;

            _grid.SuspendLayout();
            _grid.Rows.Clear();

            foreach (AlcoMemoryRecord record in _records)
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
        }

        private void SetBusy(bool busy)
        {
            _read.Enabled = !busy;
            _cancel.Enabled = busy;
            _export.Enabled = !busy && _records.Count > 0;
            _deviceCombo.Enabled = !busy;
        }

        private void ExportCsv()
        {
            if (_records.Count == 0)
            {
                MessageBox.Show(this, "Нет данных для экспорта.", "AlcoBarrier",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string ip = (_deviceCombo.SelectedItem as AlcoDeviceSetting)?.IpAddress ?? "device";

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

                    foreach (AlcoMemoryRecord record in _records)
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
                    }

                    File.WriteAllText(dialog.FileName, builder.ToString(), new UTF8Encoding(true));
                    _status.Text = $"Экспортировано записей: {_records.Count}";
                    Logger.Info($"Память алкотестера: экспортировано {_records.Count} записей в {dialog.FileName}");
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
