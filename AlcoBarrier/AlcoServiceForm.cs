using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AlcoBarrier
{
    /// <summary>
    /// Сервисное окно API алкотестера: getInf, getStat, setInd,
    /// startTest/stopTest, getConf/setConf (произвольный JSON).
    /// </summary>
    internal sealed class AlcoServiceForm : Form
    {
        private readonly IList<AlcoDeviceSetting> _devices;

        private readonly ComboBox _deviceCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 240
        };
        private readonly TabControl _tabs = new TabControl { Dock = DockStyle.Fill };
        private readonly Label _status = new Label
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Dock = DockStyle.Bottom,
            Padding = new Padding(8, 5, 8, 5)
        };

        private readonly TextBox _infoBox = CreateJsonBox(true);
        private readonly TextBox _statBox = CreateJsonBox(true);
        private readonly TextBox _indResponse = CreateJsonBox(true);
        private readonly TextBox _measureResponse = CreateJsonBox(true);
        private readonly TextBox _configBox = CreateJsonBox(false);
        private readonly TextBox _configResponse = CreateJsonBox(true);

        private readonly ComboBox _out1 = CreateChoice();
        private readonly ComboBox _out2 = CreateChoice();
        private readonly ComboBox _out3 = CreateChoice();
        private readonly ComboBox _out4 = CreateChoice();
        private readonly ComboBox _lred = CreateChoice();
        private readonly ComboBox _lgreen = CreateChoice();
        private readonly TextBox _displayText = new TextBox { Width = 240 };
        private readonly TextBox _displayTime = new TextBox { Width = 60 };
        private readonly TextBox _buzzerCount = new TextBox { Width = 60 };
        private readonly TextBox _buzzerOn = new TextBox { Width = 70 };
        private readonly TextBox _buzzerOff = new TextBox { Width = 70 };

        private bool _busy;

        public AlcoServiceForm(IList<AlcoDeviceSetting> devices)
        {
            _devices = devices ?? new List<AlcoDeviceSetting>();

            Text = "Сервис алкотестера";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1040, 650);
            MinimumSize = new Size(820, 480);
            ShowInTaskbar = true;

            BuildLayout();

            foreach (AlcoDeviceSetting device in _devices)
                _deviceCombo.Items.Add(device);

            if (_deviceCombo.Items.Count > 0)
                _deviceCombo.SelectedIndex = 0;
        }

        private void BuildLayout()
        {
            var devicePanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 42,
                Padding = new Padding(8, 7, 8, 7),
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false
            };
            devicePanel.Controls.Add(new Label
            {
                Text = "Алкотестер:",
                AutoSize = true,
                Margin = new Padding(3, 7, 3, 3)
            });
            devicePanel.Controls.Add(_deviceCombo);

            BuildInfoTab();
            BuildStatusTab();
            BuildIndicationTab();
            BuildMeasurementTab();
            BuildConfigTab();

            Controls.Add(_tabs);
            Controls.Add(devicePanel);
            Controls.Add(_status);
        }

        private void BuildInfoTab()
        {
            BuildReadTab("Информация", "{\"cmdType\":\"getInf\"}", _infoBox);
        }

        private void BuildStatusTab()
        {
            BuildReadTab("Статус", "{\"cmdType\":\"getStat\"}", _statBox);
        }

        private void BuildReadTab(string title, string command, TextBox output)
        {
            var page = new TabPage(title);
            var panel = new Panel { Dock = DockStyle.Fill };

            var top = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 40,
                Padding = new Padding(6, 6, 6, 6)
            };
            var read = new Button { Text = "Прочитать", Width = 120, Height = 28 };
            read.Click += async (s, e) => await SendRequestAsync(command, output);
            top.Controls.Add(read);

            panel.Controls.Add(output);
            panel.Controls.Add(top);
            page.Controls.Add(panel);
            _tabs.TabPages.Add(page);
        }

        private void BuildIndicationTab()
        {
            var page = new TabPage("Индикация");
            var panel = new Panel { Dock = DockStyle.Fill };

            var top = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 140,
                Padding = new Padding(6, 4, 6, 4),
                WrapContents = true
            };

            AddLabeled(top, "OUT1:", _out1);
            AddLabeled(top, "OUT2:", _out2);
            AddLabeled(top, "OUT3:", _out3);
            AddLabeled(top, "OUT4:", _out4);
            AddLabeled(top, "Красный:", _lred);
            AddLabeled(top, "Зелёный:", _lgreen);
            AddLabeled(top, "Текст дисплея:", _displayText);
            AddLabeled(top, "Время, с:", _displayTime);
            AddLabeled(top, "Buzzer кол-во:", _buzzerCount);
            AddLabeled(top, "Звук, мс:", _buzzerOn);
            AddLabeled(top, "Пауза, мс:", _buzzerOff);

            var send = new Button { Text = "Отправить setInd", Width = 150, Height = 28 };
            send.Click += async (s, e) => await SendSetIndAsync();
            top.Controls.Add(send);

            panel.Controls.Add(_indResponse);
            panel.Controls.Add(top);
            page.Controls.Add(panel);
            _tabs.TabPages.Add(page);
        }

        private void BuildMeasurementTab()
        {
            var page = new TabPage("Измерение");
            var panel = new Panel { Dock = DockStyle.Fill };

            var top = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 40,
                Padding = new Padding(6, 6, 6, 6)
            };

            var start = new Button { Text = "Старт", Width = 110, Height = 28 };
            var stop = new Button { Text = "Стоп", Width = 110, Height = 28 };
            start.Click += async (s, e) =>
            {
                if (MessageBox.Show(this, "Запустить измерение на алкотестере?", "AlcoBarrier",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;

                await SendRequestAsync("{\"cmdType\":\"startTest\",\"WaitResult\":\"Off\"}",
                    _measureResponse);
            };
            stop.Click += async (s, e) =>
                await SendRequestAsync("{\"cmdType\":\"stopTest\"}", _measureResponse);

            top.Controls.Add(start);
            top.Controls.Add(stop);

            panel.Controls.Add(_measureResponse);
            panel.Controls.Add(top);
            page.Controls.Add(panel);
            _tabs.TabPages.Add(page);
        }

        private void BuildConfigTab()
        {
            var page = new TabPage("Настройки (JSON)");
            var panel = new Panel { Dock = DockStyle.Fill };

            var top = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 40,
                Padding = new Padding(6, 6, 6, 6)
            };

            var read = new Button { Text = "Прочитать getConf", Width = 150, Height = 28 };
            var send = new Button { Text = "Отправить setConf", Width = 150, Height = 28 };
            read.Click += async (s, e) =>
                await SendRequestAsync("{\"cmdType\":\"getConf\"}", _configBox);
            send.Click += async (s, e) => await SendSetConfAsync();

            top.Controls.Add(read);
            top.Controls.Add(send);

            var table = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2
            };
            table.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
            table.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
            table.Controls.Add(_configBox, 0, 0);
            table.Controls.Add(_configResponse, 0, 1);

            panel.Controls.Add(table);
            panel.Controls.Add(top);
            page.Controls.Add(panel);
            _tabs.TabPages.Add(page);
        }

        private static TextBox CreateJsonBox(bool readOnly)
        {
            return new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                ReadOnly = readOnly,
                Font = new Font("Consolas", 9.5f),
                MaxLength = 0
            };
        }

        private static ComboBox CreateChoice()
        {
            var combo = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 100
            };
            combo.Items.Add("Не менять");
            combo.Items.Add("On");
            combo.Items.Add("Off");
            combo.SelectedIndex = 0;
            return combo;
        }

        private static void AddLabeled(FlowLayoutPanel panel, string label, Control control)
        {
            panel.Controls.Add(new Label
            {
                Text = label,
                AutoSize = true,
                Margin = new Padding(8, 7, 2, 3)
            });
            control.Margin = new Padding(0, 4, 4, 3);
            panel.Controls.Add(control);
        }

        private async Task SendSetIndAsync()
        {
            try
            {
                string request = BuildSetIndCommand();
                await SendRequestAsync(request, _indResponse);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "AlcoBarrier",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private string BuildSetIndCommand()
        {
            var obj = new JsonObject { ["cmdType"] = "setInd" };
            AddChoice(obj, "OUT1", _out1);
            AddChoice(obj, "OUT2", _out2);
            AddChoice(obj, "OUT3", _out3);
            AddChoice(obj, "OUT4", _out4);
            AddChoice(obj, "LRED", _lred);
            AddChoice(obj, "LGREEN", _lgreen);

            string displayText = _displayText.Text.Trim();
            if (displayText.Length > 32)
                throw new InvalidOperationException("Текст дисплея — максимум 32 символа.");

            if (displayText.Length > 0)
            {
                var display = new JsonObject { ["Text"] = displayText };
                if (!string.IsNullOrWhiteSpace(_displayTime.Text))
                {
                    if (!int.TryParse(_displayTime.Text.Trim(), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out int seconds) || seconds < 0)
                        throw new InvalidOperationException("Время показа текста должно быть целым числом.");
                    display["TimeInSec"] = seconds;
                }
                obj["DISPLAY"] = display;
            }

            if (!string.IsNullOrWhiteSpace(_buzzerCount.Text) ||
                !string.IsNullOrWhiteSpace(_buzzerOn.Text) ||
                !string.IsNullOrWhiteSpace(_buzzerOff.Text))
            {
                int count = ParseOrDefault(_buzzerCount.Text, 1, "Количество звуков");
                int on = ParseOrDefault(_buzzerOn.Text, 100, "Длительность звука");
                int off = ParseOrDefault(_buzzerOff.Text, 100, "Пауза между звуками");

                if (count <= 0 || on <= 0 || off < 0)
                    throw new InvalidOperationException("Параметры звука должны быть положительными.");

                obj["BUZZER"] = new JsonObject
                {
                    ["Count"] = count,
                    ["TimeOnInMSec"] = on,
                    ["TimeOffInMSec"] = off
                };
            }

            if (obj.Count <= 1)
                throw new InvalidOperationException("Выберите хотя бы один параметр индикации.");

            return obj.ToJsonString();
        }

        private static void AddChoice(JsonObject obj, string name, ComboBox combo)
        {
            if (combo.SelectedIndex <= 0)
                return;

            obj[name] = combo.SelectedItem.ToString();
        }

        private static int ParseOrDefault(string text, int defaultValue, string name)
        {
            if (string.IsNullOrWhiteSpace(text))
                return defaultValue;

            if (!int.TryParse(text.Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int value))
                throw new InvalidOperationException($"{name}: укажите целое число.");

            return value;
        }

        private async Task SendSetConfAsync()
        {
            string json = _configBox.Text.Trim();
            if (json.Length == 0)
            {
                MessageBox.Show(this, "Сначала прочитайте настройки или введите JSON.",
                    "AlcoBarrier", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string request;
            try
            {
                JsonNode node = JsonNode.Parse(json);
                if (!(node is JsonObject obj))
                    throw new InvalidOperationException("Нужен JSON-объект настроек.");

                obj["cmdType"] = "setConf";
                request = obj.ToJsonString();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Некорректный JSON: " + ex.Message, "AlcoBarrier",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (MessageBox.Show(this,
                    "Отправить настройки в устройство?\n" +
                    "Смена сетевых параметров может разорвать связь с алкотестером.",
                    "AlcoBarrier", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;

            await SendRequestAsync(request, _configResponse);
        }

        private async Task SendRequestAsync(string request, TextBox output)
        {
            if (_busy)
                return;

            if (!(_deviceCombo.SelectedItem is AlcoDeviceSetting device))
            {
                MessageBox.Show(this, "Сначала выберите алкотестер.", "AlcoBarrier",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _busy = true;
            _status.Text = "Выполнение команды...";

            try
            {
                using (var reader = new RequestAlcoReader(device.IpAddress, TimeSpan.FromSeconds(15)))
                {
                    string response = await reader.GetRequestCmd(request, CancellationToken.None);
                    if (IsDisposed)
                        return;

                    output.Text = PrettyJson(response);
                    Logger.Info($"API {device.IpAddress}: {GetCommandType(request)} — ответ получен");
                    _status.Text = IsErrorResponse(response)
                        ? "Команда вернула ошибку"
                        : "Команда выполнена";
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"API {device.IpAddress}: {GetCommandType(request)} — ошибка", ex);
                if (!IsDisposed)
                {
                    output.Text = "Ошибка: " + ex.Message;
                    _status.Text = "Ошибка выполнения команды";
                }
            }
            finally
            {
                _busy = false;
            }
        }

        private static string GetCommandType(string request)
        {
            try
            {
                return JsonNode.Parse(request)?["cmdType"]?.ToString() ?? "command";
            }
            catch
            {
                return "command";
            }
        }

        private static bool IsErrorResponse(string response)
        {
            if (string.IsNullOrWhiteSpace(response))
                return true;

            if (response.StartsWith("Message", StringComparison.OrdinalIgnoreCase))
                return true;

            return response.IndexOf("\"Result\"", StringComparison.OrdinalIgnoreCase) >= 0 &&
                   response.IndexOf("\"Fail\"", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string PrettyJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return json ?? string.Empty;

            try
            {
                JsonNode node = JsonNode.Parse(json);
                return node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? json;
            }
            catch
            {
                return json;
            }
        }
    }
}
