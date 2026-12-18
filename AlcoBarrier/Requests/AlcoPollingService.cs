using System;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    /// <summary>
    /// Опрос памяти алкотестера с чекпоинтом: не перечитывает уже обработанную
    /// запись после перезапуска, догоняет пропущенные записи и повторяет getLog.
    /// ДОБАВЛЕНО (P2.5): раньше последний адрес хранился только в памяти, поэтому
    /// после каждого старта последняя запись обрабатывалась повторно (дубли в loguser),
    /// а сбой getLog приводил к потере записи.
    /// </summary>
    public sealed class AlcoPollingService
    {
        /// <summary>Сколько записей максимум дочитывать за один цикл после простоя.</summary>
        public const int MaxCatchUpRecords = 50;

        /// <summary>Сколько раз повторять getLog перед ошибкой.</summary>
        public const int GetLogRetries = 3;

        private const string GetLogInfCommand = "{\"cmdType\":\"getLogInf\"}";

        private readonly Func<string, CancellationToken, Task<string>> _send;
        private readonly Func<string> _getCheckpoint;
        private readonly Action<string> _saveCheckpoint;
        private readonly Func<string, CancellationToken, Task> _processRecord;
        private readonly Func<int, CancellationToken, Task> _delay;
        private readonly Action<string> _info;
        private readonly Action<string> _warning;
        private readonly Action<bool, int> _health;

        private int _consecutiveFailures;
        private bool _catchUpFailureLogged;
        private bool _healthOnlineReported;

        public AlcoPollingService(
            Func<string, CancellationToken, Task<string>> send,
            Func<string> getCheckpoint,
            Action<string> saveCheckpoint,
            Func<string, CancellationToken, Task> processRecord,
            Func<int, CancellationToken, Task> delay,
            Action<string> info = null,
            Action<string> warning = null,
            Action<bool, int> health = null)
        {
            _send = send ?? throw new ArgumentNullException(nameof(send));
            _getCheckpoint = getCheckpoint ?? throw new ArgumentNullException(nameof(getCheckpoint));
            _saveCheckpoint = saveCheckpoint ?? throw new ArgumentNullException(nameof(saveCheckpoint));
            _processRecord = processRecord ?? throw new ArgumentNullException(nameof(processRecord));
            _delay = delay ?? throw new ArgumentNullException(nameof(delay));
            _info = info ?? Logger.Info;
            _warning = warning ?? Logger.Warning;
            _health = health;
        }

        /// <summary>Текущее число подряд идущих неудачных опросов.</summary>
        public int ConsecutiveFailures => _consecutiveFailures;

        public async Task RunAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await PollOnceAsync(token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _consecutiveFailures++;
                    _healthOnlineReported = false;
                    _health?.Invoke(false, _consecutiveFailures);
                    if (_consecutiveFailures == 1)
                        _warning($"AlcoPolling: ошибка опроса: {ExceptionText.Describe(ex)}");
                }

                try
                {
                    await _delay(GetPollDelayMs(_consecutiveFailures), token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        /// <summary>
        /// Один цикл: getLogInf, догонка записей до последней. Возвращает false,
        /// если getLogInf не дал корректный LastRecord.
        /// </summary>
        public async Task<bool> PollOnceAsync(CancellationToken token)
        {
            string result;
            try
            {
                result = await _send(GetLogInfCommand, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Fail($"AlcoReader: ошибка getLogInf: {ExceptionText.Describe(ex)}");
            }

            string lastRecord = ParseMemAddr(result, "LastRecord");
            if (string.IsNullOrEmpty(lastRecord))
            {
                bool transport = result != null &&
                                 result.StartsWith("Message :", StringComparison.Ordinal);
                return Fail(transport ? "AlcoReader connection lost"
                                      : "AlcoReader: некорректный или пустой ответ getLogInf");
            }

            string checkpoint = _getCheckpoint() ?? string.Empty;

            // Первый запуск после обновления: принимаем текущую запись за чекпоинт,
            // чтобы не продублировать уже сохранённый замер.
            if (string.IsNullOrEmpty(checkpoint))
            {
                _saveCheckpoint(lastRecord);
                _info($"AlcoPolling: чекпоинт инициализирован {lastRecord}; " +
                      "последняя запись устройства не перечитывается");
                MarkSuccess();
                return true;
            }

            if (!TryParseAddress(checkpoint, out ulong checkpointAddress) ||
                !TryParseAddress(lastRecord, out ulong lastAddress))
            {
                _saveCheckpoint(lastRecord);
                _warning($"AlcoPolling: некорректный чекпоинт '{checkpoint}' — сброшен на {lastRecord}");
                MarkSuccess();
                return true;
            }

            if (checkpointAddress > lastAddress)
            {
                _warning($"AlcoPolling: чекпоинт {checkpointAddress} больше последней записи " +
                         $"{lastAddress} — память устройства изменилась, чекпоинт сброшен");
                _saveCheckpoint(lastRecord);
                MarkSuccess();
                return true;
            }

            if (checkpointAddress == lastAddress)
            {
                MarkSuccess();
                return true;
            }

            bool failed = false;
            int processed = 0;
            ulong address = checkpointAddress + 1;

            while (address <= lastAddress && processed < MaxCatchUpRecords)
            {
                string record = await ReadRecordWithRetry(address.ToString(CultureInfo.InvariantCulture), token);
                if (record == null)
                {
                    failed = true;
                    break;
                }

                string actual = ParseMemAddr(record, "Records");
                ulong actualAddress = address;
                if (!string.IsNullOrEmpty(actual) && TryParseAddress(actual, out ulong parsedActual) &&
                    parsedActual != address)
                {
                    if (parsedActual < address)
                    {
                        // Память устройства изменилась/перезаписана: не пытаемся
                        // догонять по старым адресам, иначе можно зациклиться.
                        _warning($"AlcoPolling: getLog({address}) вернул запись {parsedActual} " +
                                 "— память устройства изменилась, чекпоинт сброшен на последнюю запись");
                        _saveCheckpoint(lastRecord);
                        MarkSuccess();
                        return true;
                    }

                    _warning($"AlcoPolling: getLog({address}) вернул запись {parsedActual} — " +
                             "адрес перезаписан, продолжаю с неё");
                    actualAddress = parsedActual;
                }

                try
                {
                    await _processRecord(record, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _warning($"AlcoPolling: обработка записи {address} не удалась: {ExceptionText.Describe(ex)}");
                    failed = true;
                    break;
                }

                _saveCheckpoint(actualAddress.ToString(CultureInfo.InvariantCulture));
                processed++;
                address = actualAddress + 1;
            }

            if (processed >= MaxCatchUpRecords && address <= lastAddress)
            {
                _warning($"AlcoPolling: за один цикл обработано {MaxCatchUpRecords} записей, " +
                         $"осталось до {lastAddress}; продолжу на следующем цикле");
            }

            if (failed)
            {
                _consecutiveFailures++;
                _healthOnlineReported = false;
                _health?.Invoke(false, _consecutiveFailures);
                if (!_catchUpFailureLogged)
                {
                    _catchUpFailureLogged = true;
                    _warning($"AlcoPolling: догонка остановлена на записи {address}; " +
                             "повторю на следующем цикле");
                }

                return true;
            }

            MarkSuccess();
            return true;
        }

        private void MarkSuccess()
        {
            if (_consecutiveFailures > 0)
                _info($"AlcoReader connection restored after {_consecutiveFailures} failure(s)");

            _consecutiveFailures = 0;
            _catchUpFailureLogged = false;

            if (!_healthOnlineReported)
            {
                _healthOnlineReported = true;
                _health?.Invoke(true, 0);
            }
        }

        private bool Fail(string message)
        {
            _consecutiveFailures++;
            _healthOnlineReported = false;
            _health?.Invoke(false, _consecutiveFailures);
            if (_consecutiveFailures == 1)
                _warning(message);
            return false;
        }

        private async Task<string> ReadRecordWithRetry(string address, CancellationToken token)
        {
            string command = $"{{\"cmdType\":\"getLog\",\"Position\":\"fromAddr\",\"MemAddr\":\"{address}\"}}";

            for (int attempt = 1; attempt <= GetLogRetries; attempt++)
            {
                token.ThrowIfCancellationRequested();

                string result = null;
                try
                {
                    result = await _send(command, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (attempt == GetLogRetries)
                        _warning($"AlcoPolling: getLog({address}) не удался после {attempt} попыток: {ExceptionText.Describe(ex)}");
                }

                if (!string.IsNullOrEmpty(ParseMemAddr(result, "Records")))
                    return result;

                if (attempt < GetLogRetries)
                {
                    try
                    {
                        await _delay(500 * attempt, token);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                }
            }

            return null;
        }

        private static string ParseMemAddr(string json, string root)
        {
            try
            {
                JsonNode node = JsonNode.Parse(json);
                if (node == null)
                    return null;

                if (root == "LastRecord")
                    return node["LastRecord"]?["MemAddr"]?.ToString();

                return node["Records"]?[0]?["MemAddr"]?.ToString();
            }
            catch
            {
                return null;
            }
        }

        private static bool TryParseAddress(string value, out ulong address)
        {
            return ulong.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out address);
        }

        private static int GetPollDelayMs(int consecutiveFailures)
        {
            if (consecutiveFailures == 0) return 250;
            if (consecutiveFailures <= 2) return 500;
            if (consecutiveFailures <= 5) return 1000;
            if (consecutiveFailures <= 10) return 3000;
            return 5000;
        }
    }
}
