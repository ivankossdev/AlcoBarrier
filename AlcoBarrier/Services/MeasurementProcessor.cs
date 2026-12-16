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
        private readonly CardOperationLock _cardLocks;
        private readonly DeviceClockRegistry _clockOffsets;
        private bool _cardNotReportedLogged;

        private static readonly string[] MeasurementTimeFormats =
        {
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-dd HH:mm:ss.FFFFFFF",
            "yyyy-MM-dd HH:mm",
            "yyyy-MM-dd H:mm:ss",
            "yyyy-MM-dd H:mm"
        };

        internal MeasurementProcessor(MyJson myJson, LogUsersStore logUsersStore,
            EmloeyesDB employeesDb, IInnerageClient innerageClient, EventQueue eventQueue,
            CardOperationLock cardLocks = null, DeviceClockRegistry clockOffsets = null)
        {
            _myJson = myJson ?? throw new ArgumentNullException(nameof(myJson));
            _logUsersStore = logUsersStore ?? throw new ArgumentNullException(nameof(logUsersStore));
            _employeesDb = employeesDb ?? throw new ArgumentNullException(nameof(employeesDb));
            _innerageClient = innerageClient ?? throw new ArgumentNullException(nameof(innerageClient));
            _eventQueue = eventQueue ?? throw new ArgumentNullException(nameof(eventQueue));
            _cardLocks = cardLocks ?? new CardOperationLock();
            _clockOffsets = clockOffsets ?? new DeviceClockRegistry();
        }

        /// <summary>
        /// Событие для UI поднимается после успешной записи новой строки в loguser
        /// и до операции блокировки/разблокировки карты.
        /// </summary>
        internal event EventHandler<MeasurementReceivedEventArgs> MeasurementReceived;

        internal async Task ProcessAsync(string result, string deviceIp, CancellationToken token)
        {
            string[] rows = await Task.Run(
                () => _myJson.GetArrayResult(result, out _),
                token);

            if (rows[0] != null && rows[1] != null && rows[2] != null)
            {
                string memAddr = MyJson.GetMemAddr(result);
                bool inserted = await Task.Run(
                    () => _logUsersStore.WriteRow(rows, memAddr, deviceIp), token);

                if (!inserted && !string.IsNullOrEmpty(memAddr))
                {
                    Logger.Info($"loguser: запись MemAddr={memAddr} ({deviceIp}) уже есть, " +
                                "дубль не записан");
                }

                // Строку в таблицу показываем только после успешной записи в loguser
                // и только для новой записи: повторная обработка после сбоя не должна
                // добавлять в окно дубль.
                if (inserted)
                {
                    MeasurementReceived?.Invoke(this,
                        new MeasurementReceivedEventArgs(rows[0], rows[1], rows[2], rows[3],
                            rows[4], deviceIp));
                }

                // ИЗМЕНЕНО (пункт 4): «карта не передана» и «карта неизвестна» —
                // разные ситуации.
                if (rows[4] == null)
                {
                    LogCardNotReported();
                }
                else
                {
                    bool positive = IsPositiveMeasurement(rows[2]);
                    bool zero = !positive && IsZeroMeasurement(rows[2]);
                    if (positive || zero)
                        await ProcessCardActionAsync(rows, deviceIp, positive, token);
                }
            }
            else
            {
                // ДОБАВЛЕНО (P2.4): служебные события 9/10 — только строка в логе.
                LogDeviceEvent(result);
            }
        }

        private async Task ProcessCardActionAsync(string[] rows, string deviceIp, bool positive,
            CancellationToken token)
        {
            string cardCode = rows[4];
            // Полный Wiegand-код не меняется при появлении/исчезновении сотрудника,
            // поэтому именно он используется для блокировки, events и состояния карты.
            string cardIdentity = rows.Length > 5 && !string.IsNullOrEmpty(rows[5])
                ? rows[5]
                : cardCode;

            using (await _cardLocks.AcquireAsync(cardIdentity, token))
            {
                long measurementTicks = GetMeasurementTicks(rows[0], rows[1], cardCode, deviceIp);
                long lastTicks = await _eventQueue.GetLastMeasurementTicksAsync(cardIdentity, token);
                if (measurementTicks <= lastTicks)
                {
                    Logger.Info($"Карта {cardCode} ({deviceIp}): замер {rows[0]} {rows[1]} " +
                                "не новее уже обработанного, действие по карте пропущено");
                    return;
                }

                string[] data = await Task.Run(() => _employeesDb.GetUserParam(cardCode), token);
                if (data == null)
                {
                    // Карта передана устройством, но сотрудник ещё не синхронизирован
                    // или сопоставление неоднозначно. Не теряем действие: сохраняем
                    // задачу с устойчивым идентификатором, планировщик повторит её
                    // после появления однозначной карты в employees.
                    string[] pending = new[]
                    {
                        string.Empty,
                        cardIdentity,
                        CardActions.PendingHex(cardIdentity),
                        string.Empty
                    };
                    string action = positive ? CardActions.Block : CardActions.Unblock;
                    await _eventQueue.CommitCardActionAsync(pending, measurementTicks, action, token);

                    Logger.Warning($"Карта {cardCode} ({deviceIp}): не найдена или неоднозначна " +
                                   "в employees; " +
                                   (positive ? "блокировка" : "разблокировка") +
                                   " отложена до синхронизации");
                    return;
                }

                // В events храним устойчивый идентификатор, а не выбранный номер карты:
                // он может измениться, когда сотрудник появится в employees.
                string[] eventData = new[] { data[0], cardIdentity, data[2], data[3] };

                if (positive)
                {
                    // ИЗМЕНЕНО: любой результат больше 0.00 блокирует карту сразу,
                    // без ожидания blockdate.
                    bool blocked = await _innerageClient.BlockedUser(true,
                        data[0], data[2], data[3], token);

                    if (blocked)
                    {
                        int removed = await _eventQueue.CommitCardActionAsync(eventData,
                            measurementTicks, null, token);
                        if (removed > 0)
                        {
                            Logger.Info($"Мгновенная блокировка: у карты {data[2]} " +
                                        $"удалено ожидающих событий: {removed}");
                        }
                    }
                    else
                    {
                        // Не удалось заблокировать сразу — оставляем задачу таймеру
                        // для повтора с backoff. Новая задача заменяет старую.
                        await _eventQueue.CommitCardActionAsync(eventData, measurementTicks,
                            CardActions.Block, token);
                        Logger.Warning($"Мгновенная блокировка карты {data[2]} не удалась, " +
                                       "задача оставлена для повтора");
                    }
                }
                else
                {
                    // Замер 0.00: снимаем блокировку и удаляем ожидающие события.
                    // Если разблокировать сразу не удалось, сохраняем задачу на повтор.
                    bool unblocked = await _innerageClient.BlockedUser(false,
                        data[0], data[2], data[3], token);

                    int removed = await _eventQueue.CommitCardActionAsync(eventData,
                        measurementTicks, unblocked ? null : CardActions.Unblock, token);
                    if (removed > 0)
                    {
                        Logger.Info($"Замер 0.00: у карты {data[2]} удалено событий: {removed} " +
                                    $"({deviceIp})");
                    }

                    if (!unblocked)
                    {
                        Logger.Warning($"Замер 0.00: не удалось разблокировать карту {data[2]}, " +
                                       "задача оставлена для повтора");
                    }
                }
            }
        }

        private long GetMeasurementTicks(string date, string time, string cardCode,
            string deviceIp)
        {
            string text = (date ?? string.Empty) + " " + (time ?? string.Empty);
            text = text.Trim();

            if (DateTime.TryParseExact(text, MeasurementTimeFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out DateTime parsed) ||
                DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None,
                    out parsed))
            {
                // Время устройства и время ПК могут расходиться. Если смещение часов
                // известно, приводим отметку замера к шкале ПК. До первого успешного
                // чтения времени устройства используем время получения записи.
                if (_clockOffsets.TryGetOffset(deviceIp, out TimeSpan offset))
                {
                    long normalizedTicks = parsed.Ticks - offset.Ticks;
                    long nowTicks = DateTime.Now.Ticks;
                    return Math.Min(normalizedTicks, nowTicks);
                }

                return DateTime.Now.Ticks;
            }

            Logger.Warning($"Замер карты {cardCode} ({deviceIp}): не удалось разобрать дату/время " +
                           $"'{text}', используется время получения");
            return DateTime.Now.Ticks;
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
