using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    internal sealed class MeasurementReceivedEventArgs : EventArgs
    {
        internal MeasurementReceivedEventArgs(string date, string time, string promille,
            string employee, string cardCode, string deviceIp)
        {
            Date = date;
            Time = time;
            Promille = promille;
            Employee = employee;
            CardCode = cardCode;
            DeviceIp = deviceIp;
        }

        internal string Date { get; }
        internal string Time { get; }
        internal string Promille { get; }
        internal string Employee { get; }
        internal string CardCode { get; }
        internal string DeviceIp { get; }
    }

    /// <summary>
    /// Обработка одной записи getLog: разбор, запись в loguser, блокировка или
    /// разблокировка карты и постановка задачи на повтор. Логика перенесена из
    /// MainForm без изменения порядка действий.
    /// </summary>
    internal sealed class MeasurementProcessor
    {
        private readonly MyJson _myJson;
        private readonly LogUsersStore _logUsersStore;
        private readonly EmloeyesDB _employeesDb;
        private readonly IInnerageClient _innerageClient;
        private readonly EventQueue _eventQueue;
        private bool _cardNotReportedLogged;

        internal MeasurementProcessor(MyJson myJson, LogUsersStore logUsersStore,
            EmloeyesDB employeesDb, IInnerageClient innerageClient, EventQueue eventQueue)
        {
            _myJson = myJson ?? throw new ArgumentNullException(nameof(myJson));
            _logUsersStore = logUsersStore ?? throw new ArgumentNullException(nameof(logUsersStore));
            _employeesDb = employeesDb ?? throw new ArgumentNullException(nameof(employeesDb));
            _innerageClient = innerageClient ?? throw new ArgumentNullException(nameof(innerageClient));
            _eventQueue = eventQueue ?? throw new ArgumentNullException(nameof(eventQueue));
        }

        /// <summary>
        /// Событие для UI поднимается в тот же момент, что и прежний вызов
        /// AddRowToGrid: до записи в loguser и до блокировки.
        /// </summary>
        internal event EventHandler<MeasurementReceivedEventArgs> MeasurementReceived;

        internal async Task ProcessAsync(string result, string deviceIp, CancellationToken token)
        {
            string[] rows = await Task.Run(
                () => _myJson.GetArrayResult(result, out _),
                token);

            if (rows[0] != null && rows[1] != null && rows[2] != null)
            {
                MeasurementReceived?.Invoke(this,
                    new MeasurementReceivedEventArgs(rows[0], rows[1], rows[2], rows[3], rows[4],
                        deviceIp));

                string memAddr = MyJson.GetMemAddr(result);
                bool inserted = await Task.Run(
                    () => _logUsersStore.WriteRow(rows, memAddr, deviceIp), token);

                if (!inserted && !string.IsNullOrEmpty(memAddr))
                {
                    Logger.Info($"loguser: запись MemAddr={memAddr} ({deviceIp}) уже есть, " +
                                "дубль не записан");
                }

                // ИЗМЕНЕНО (пункт 4): «карта не передана» и «карта неизвестна» —
                // разные ситуации.
                if (rows[4] == null)
                {
                    LogCardNotReported();
                }
                else if (IsPositiveMeasurement(rows[2]))
                {
                    string[] data = await Task.Run(() => _employeesDb.GetUserParam(rows[4]), token);
                    if (data != null)
                    {
                        // ИЗМЕНЕНО: любой результат больше 0.00 блокирует карту сразу,
                        // без ожидания blockdate.
                        bool blocked = await _innerageClient.BlockedUser(true,
                            data[0], data[2], data[3], token);

                        if (blocked)
                        {
                            int removed = await _eventQueue.RemoveForCardAsync(data, token);
                            if (removed > 0)
                            {
                                Logger.Info($"Мгновенная блокировка: у карты {data[2]} " +
                                            $"удалено ожидающих событий: {removed}");
                            }
                        }
                        else
                        {
                            // Не удалось заблокировать сразу — оставляем задачу таймеру
                            // для повтора с backoff.
                            await _eventQueue.AddAsync(data, token);
                            Logger.Warning($"Мгновенная блокировка карты {data[2]} не удалась, " +
                                           "задача оставлена для повтора");
                        }
                    }
                    else
                    {
                        Logger.Warning($"Unknown card: {rows[4]} ({deviceIp}, positive, no block)");
                    }
                }
                else if (IsZeroMeasurement(rows[2]))
                {
                    string[] data = await Task.Run(() => _employeesDb.GetUserParam(rows[4]), token);
                    if (data != null)
                    {
                        // Замер 0.00: снимаем блокировку с карты текущего замера
                        // и удаляем её ожидающие события, чтобы таймер не заблокировал снова.
                        int removed = await _eventQueue.RemoveForCardAsync(data, token);
                        if (removed > 0)
                        {
                            Logger.Info($"Замер 0.00: у карты {data[2]} удалено событий: {removed} " +
                                        $"({deviceIp})");
                        }

                        await _innerageClient.BlockedUser(false,
                            data[0], data[2], data[3], token);
                    }
                    else
                    {
                        Logger.Warning($"Unknown card: {rows[4]} ({deviceIp}, zero, no unblock)");
                    }
                }
            }
            else
            {
                // ДОБАВЛЕНО (P2.4): служебные события 9/10 — только строка в логе.
                LogDeviceEvent(result);
            }
        }

        internal static bool IsZeroMeasurement(string formattedValue)
        {
            return TryGetPromille(formattedValue, out decimal value) && value == 0m;
        }

        internal static bool IsPositiveMeasurement(string formattedValue)
        {
            return TryGetPromille(formattedValue, out decimal value) && value > 0m;
        }

        private static bool TryGetPromille(string formattedValue, out decimal value)
        {
            value = 0m;
            if (string.IsNullOrWhiteSpace(formattedValue))
                return false;

            int space = formattedValue.IndexOf(' ');
            string number = space > 0 ? formattedValue.Substring(0, space) : formattedValue;
            number = number.Replace(',', '.');

            return decimal.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        // ИЗМЕНЕНО (пункт 4): устройство по умолчанию не записывает Wiegand-коды
        // в память событий, поэтому замер может прийти без номера карты. Это не ошибка
        // сопоставления («Unknown card»), а отсутствие данных от блока сопряжения.
        private void LogCardNotReported()
        {
            if (_cardNotReportedLogged) return;

            _cardNotReportedLogged = true;
            Logger.Warning("Алкотестер не передаёт код карты (WiegandLSB отсутствует или равен 0): " +
                           "замеры сохраняются, но привязать их к сотрудникам и выполнить блокировку нельзя. " +
                           "Проверьте, что блок сопряжения записывает Wiegand-коды в память событий " +
                           "(по умолчанию запись запрещена) и что считыватель подключён к Wiegand-входу.");
        }

        /// <summary>
        /// ДОБАВЛЕНО (P2.4): служебные события устройства 9 («Информация о карте доступа»)
        /// и 10 («Выход из измерения из-за прерванного выдоха») пишутся только в лог.
        /// В БД и в блокировку они не попадают.
        /// </summary>
        private void LogDeviceEvent(string json)
        {
            DeviceEvent deviceEvent = _myJson.GetDeviceEvent(json);
            if (deviceEvent == null)
                return;

            if (deviceEvent.Code != "9" && deviceEvent.Code != "10")
                return;

            string description = deviceEvent.Description;
            if (string.IsNullOrWhiteSpace(description))
            {
                description = deviceEvent.Code == "9"
                    ? "информация о карте доступа"
                    : "выход из измерения из-за прерванного выдоха";
            }

            string card;
            if (string.IsNullOrEmpty(deviceEvent.CardNumber))
                card = "карта не передана";
            else if (string.IsNullOrEmpty(deviceEvent.EmployeeName))
                card = "карта " + deviceEvent.CardNumber;
            else
                card = $"карта {deviceEvent.CardNumber} ({deviceEvent.EmployeeName})";

            Logger.Info($"Устройство: событие {deviceEvent.Code} ({description}) " +
                        $"{deviceEvent.Date} {deviceEvent.Time}, {card}");
        }
    }
}
