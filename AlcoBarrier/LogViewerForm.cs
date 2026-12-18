using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;

namespace AlcoBarrier
{
    /// <summary>
    /// Встроенный просмотр логов программы и сохранение их копий.
    /// Нужен потому, что при включённом UAC Проводник Windows работает без прав
    /// администратора и не может открыть каталог данных, закрытый ACL.
    /// </summary>
    internal sealed class LogViewerForm : Form
    {
        private readonly string _logsDirectory;

        private readonly SplitContainer _split = new SplitContainer();
        private readonly ListBox _files = new ListBox();
        private readonly TextBox _content = new TextBox();
        private readonly Button _refresh = new Button { Text = "Обновить", Width = 100, Height = 28 };
        private readonly Button _saveSelected = new Button { Text = "Скачать выбранный...", Width = 170, Height = 28 };
        private readonly Button _saveAll = new Button { Text = "Скачать все (ZIP)...", Width = 165, Height = 28 };
        private readonly Label _status = new Label();

        private List<string> _logFiles = new List<string>();
        private bool _suppressSelection;

        public LogViewerForm(string logsDirectory)
        {
            _logsDirectory = logsDirectory ?? throw new ArgumentNullException(nameof(logsDirectory));

            Text = "Логи программы";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1000, 600);
            MinimumSize = new Size(700, 400);
            ShowInTaskbar = true;
            KeyPreview = true;

            BuildLayout();

            _refresh.Click += (s, e) => RefreshList();
            _saveSelected.Click += (s, e) => SaveSelected();
            _saveAll.Click += (s, e) => SaveAll();

            _files.SelectedIndexChanged += (s, e) =>
            {
                if (!_suppressSelection)
                    LoadSelected();
            };

            KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.F5)
                {
                    e.Handled = true;
                    RefreshList();
                }
            };

            RefreshList();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);

            // Ширина SplitContainer ещё не известна до показа окна, поэтому
            // положение разделителя и минимальные размеры панелей задаём здесь.
            try
            {
                _split.SplitterDistance = 260;
                _split.Panel1MinSize = 180;
                _split.Panel2MinSize = 300;
            }
            catch (InvalidOperationException)
            {
            }

            ScrollToEnd();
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
            toolbar.Controls.Add(_refresh);
            toolbar.Controls.Add(_saveSelected);
            toolbar.Controls.Add(_saveAll);

            _split.Dock = DockStyle.Fill;
            _split.FixedPanel = FixedPanel.Panel1;

            _files.Dock = DockStyle.Fill;
            _files.IntegralHeight = false;
            _files.HorizontalScrollbar = true;
            _files.SelectionMode = SelectionMode.One;

            _content.Dock = DockStyle.Fill;
            _content.Multiline = true;
            _content.ReadOnly = true;
            _content.ScrollBars = ScrollBars.Both;
            _content.WordWrap = false;
            _content.MaxLength = 0;
            _content.Font = new Font("Consolas", 9F);
            _content.BackColor = SystemColors.Window;

            _split.Panel1.Controls.Add(_files);
            _split.Panel2.Controls.Add(_content);

            _status.Dock = DockStyle.Bottom;
            _status.Height = 24;
            _status.TextAlign = ContentAlignment.MiddleLeft;
            _status.AutoEllipsis = true;
            _status.ForeColor = SystemColors.GrayText;
            _status.Padding = new Padding(8, 0, 8, 0);

            Controls.Add(_split);
            Controls.Add(_status);
            Controls.Add(toolbar);
        }

        private void RefreshList()
        {
            string selectedName = null;
            int selectedIndex = _files.SelectedIndex;
            if (selectedIndex >= 0 && selectedIndex < _logFiles.Count)
                selectedName = Path.GetFileName(_logFiles[selectedIndex]);

            _logFiles = LogFiles.GetLogFiles(_logsDirectory);

            _suppressSelection = true;
            _files.BeginUpdate();
            try
            {
                _files.Items.Clear();
                foreach (string file in _logFiles)
                {
                    long length = 0;
                    try
                    {
                        length = new FileInfo(file).Length;
                    }
                    catch
                    {
                        // Файл мог быть удалён между перечислением и чтением размера.
                    }

                    _files.Items.Add(Path.GetFileName(file) + "  (" + FormatSize(length) + ")");
                }

                if (_files.Items.Count > 0)
                {
                    int newIndex = 0;
                    if (selectedName != null)
                    {
                        for (int i = 0; i < _logFiles.Count; i++)
                        {
                            if (string.Equals(Path.GetFileName(_logFiles[i]), selectedName,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                newIndex = i;
                                break;
                            }
                        }
                    }

                    _files.SelectedIndex = newIndex;
                }
            }
            finally
            {
                _files.EndUpdate();
                _suppressSelection = false;
            }

            if (_files.Items.Count == 0)
            {
                _content.Clear();
                _status.Text = "Логов пока нет. Каталог: " + _logsDirectory;
            }
            else
            {
                LoadSelected();
            }

            UpdateSaveButtons();
        }

        private void LoadSelected()
        {
            int index = _files.SelectedIndex;
            if (index < 0 || index >= _logFiles.Count)
            {
                _content.Clear();
                if (_logFiles.Count == 0)
                    _status.Text = "Логов пока нет. Каталог: " + _logsDirectory;

                UpdateSaveButtons();
                return;
            }

            string path = _logFiles[index];
            try
            {
                _content.Text = LogFiles.ReadLog(path);
                ScrollToEnd();
            }
            catch (Exception ex)
            {
                _content.Text = "Не удалось прочитать лог: " + ex.Message;
                Logger.Warning($"Логи: не удалось прочитать {path}: {ex.Message}");
            }

            long length = 0;
            try
            {
                length = new FileInfo(path).Length;
            }
            catch
            {
            }

            _status.Text = $"Файлов: {_logFiles.Count} • {Path.GetFileName(path)} " +
                           $"({FormatSize(length)}) • {_logsDirectory}";
            UpdateSaveButtons();
        }

        private void UpdateSaveButtons()
        {
            _saveSelected.Enabled = _files.SelectedIndex >= 0 &&
                                    _files.SelectedIndex < _logFiles.Count;
            _saveAll.Enabled = _logFiles.Count > 0;
        }

        private void SaveSelected()
        {
            int index = _files.SelectedIndex;
            if (index < 0 || index >= _logFiles.Count)
            {
                MessageBox.Show(this, "Выберите лог для сохранения.", "AlcoBarrier",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string source = _logFiles[index];
            using (var dialog = new SaveFileDialog
            {
                Title = "Скачать лог",
                Filter = "Лог-файлы (*.log)|*.log|Все файлы (*.*)|*.*",
                DefaultExt = "log",
                AddExtension = true,
                FileName = Path.GetFileName(source),
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                    return;

                try
                {
                    LogFiles.SaveLog(source, dialog.FileName);
                    _status.Text = "Лог сохранён: " + dialog.FileName;
                    Logger.Info($"Логи: сохранён {Path.GetFileName(source)} в {dialog.FileName}");
                }
                catch (Exception ex)
                {
                    Logger.Error("Логи: не удалось сохранить лог", ex);
                    MessageBox.Show(this, "Не удалось сохранить лог:\n" + ex.Message,
                        "AlcoBarrier", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void SaveAll()
        {
            if (_logFiles.Count == 0)
            {
                MessageBox.Show(this, "Логов для сохранения нет.", "AlcoBarrier",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using (var dialog = new SaveFileDialog
            {
                Title = "Скачать все логи",
                Filter = "ZIP-архив (*.zip)|*.zip|Все файлы (*.*)|*.*",
                DefaultExt = "zip",
                AddExtension = true,
                FileName = "alco-logs-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                    return;

                try
                {
                    int saved = LogFiles.SaveAllAsZip(_logsDirectory, dialog.FileName);
                    _status.Text = $"Сохранено файлов: {saved} в {dialog.FileName}";
                    Logger.Info($"Логи: сохранено файлов: {saved} в ZIP {dialog.FileName}");
                }
                catch (Exception ex)
                {
                    Logger.Error("Логи: не удалось сохранить ZIP-архив", ex);
                    MessageBox.Show(this, "Не удалось сохранить архив:\n" + ex.Message,
                        "AlcoBarrier", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void ScrollToEnd()
        {
            if (!IsHandleCreated || _content.TextLength == 0)
                return;

            _content.SelectionStart = _content.TextLength;
            _content.SelectionLength = 0;
            _content.ScrollToCaret();
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024)
                return bytes.ToString(CultureInfo.InvariantCulture) + " Б";
            if (bytes < 1024 * 1024)
                return (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " КБ";
            return (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " МБ";
        }
    }
}
