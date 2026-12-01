using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    public class RequestInner : IDisposable
    {
        private HttpClient client;

        private readonly string IpAddress;
        private bool _disposed;

        public RequestInner(string ip, string auth, string key)
        {
            IpAddress = ip;
            client = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(10)
            };

            // ИЗМЕНЕНО (этап C3-fix): HttpHeaders.Add не принимает пустую строку
            // (бросает FormatException). Добавляем заголовок, только если значение непустое.
            // Это защищает от дефолтов из EnsureSettings (auth="", key="") и от ручной
            // очистки настроек пользователем.
            if (!string.IsNullOrEmpty(auth))
                client.DefaultRequestHeaders.Add("Authorization", auth);
            if (!string.IsNullOrEmpty(key))
                client.DefaultRequestHeaders.Add("API-KEY", key);
        }

        async public Task<string> GetSystemInfo(CancellationToken token)
        {
            string MyResult;
            try
            {
                token.ThrowIfCancellationRequested();

                using (HttpResponseMessage response = await client.GetAsync($"http://{IpAddress}/restApi/v2/SystemInfo", token))
                {
                    // ИЗМЕНЕНО (P2): при не-2xx логируем код и тело ответа — раньше причина терялась.
                    if (!response.IsSuccessStatusCode)
                    {
                        string body = await ReadBodySnippetAsync(response);
                        Logger.Warning($"Innerage SystemInfo: HTTP {(int)response.StatusCode} {response.ReasonPhrase}; тело: {body}");
                        MyResult = $"Innerage HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
                    }
                    else
                    {
                        string responseBody = await response.Content.ReadAsStringAsync();
                        MyResult = $"{InnerageXmlParser.GetElementText(responseBody, "SystemInfo")}";
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                MyResult = $"Message :{e.Message}";
            }
            return MyResult;
        }

        /// <summary>
        /// Загружает сотрудников из Innerage и разбирает ответ.
        /// Возвращает null только при сетевой ошибке/не-2xx: тогда синхронизация
        /// не выполняется и локальная база остаётся прежней (пункт 1).
        /// ИЗМЕНЕНО (рефакторинг XmlHandler): результат разбора типизирован, а сам разбор
        /// выполняется в пуле потоков — раньше XML парсился на UI-контексте.
        /// </summary>
        async public Task<UsersParseResult> GetDictUsers(CancellationToken token)
        {
            // ИЗМЕНЕНО: Innerage отдаёт пользователей страницами (по умолчанию 25).
            // Раньше читалась только первая страница, поэтому в employees попадали
            // 25 пользователей/33 карты из 1262 пользователей. Теперь идём по
            // NextPageUrl, пока он есть, и объединяем карты со всех страниц.
            var allCards = new List<EmployeeCard>();
            string url = $"http://{IpAddress}/restApi/v2/User/User?FullObject=True&PageSize=1000";
            int page = 0;

            try
            {
                while (!string.IsNullOrEmpty(url))
                {
                    token.ThrowIfCancellationRequested();
                    page++;

                    if (page > 50)
                    {
                        Logger.Warning("GetDictUsers: превышено 50 страниц, синхронизация прервана");
                        return null;
                    }

                    string responseBody;
                    using (HttpResponseMessage response = await client.GetAsync(url, token))
                    {
                        // ИЗМЕНЕНО (P2): не-2xx — логируем код и тело и не перезаписываем базу.
                        if (!response.IsSuccessStatusCode)
                        {
                            string body = await ReadBodySnippetAsync(response);
                            Logger.Warning($"GetDictUsers: HTTP {(int)response.StatusCode} {response.ReasonPhrase} " +
                                           $"(страница {page}); тело: {body}");
                            return null;
                        }

                        responseBody = await response.Content.ReadAsStringAsync();
                    }

                    UsersParseResult pageResult = await Task.Run(
                        () => InnerageXmlParser.ParseUserCards(responseBody), token);

                    if (!pageResult.XmlParsed || !pageResult.StructureFound)
                    {
                        Logger.Warning($"GetDictUsers: страница {page} не разобрана: " +
                                       $"{pageResult.Error ?? pageResult.Warning}");
                        return null;
                    }

                    if (pageResult.UsersSeen == 0)
                    {
                        // Innerage отдаёт NextPageUrl даже для пустой страницы,
                        // поэтому конец списка — именно нулевое число пользователей.
                        break;
                    }

                    if (pageResult.Cards != null)
                        allCards.AddRange(pageResult.Cards);

                    url = InnerageXmlParser.GetNextPageUrl(responseBody);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                Logger.Warning($"GetDictUsers failed: {e.Message}");
                return null;
            }

            return new UsersParseResult
            {
                XmlParsed = true,
                StructureFound = true,
                Cards = allCards
            };
        }

        /// <summary>
        /// Блокирует (block = true, State=Unused) или разблокирует (block = false, State=Active) карту.
        /// Возвращает true, только если Innerage подтвердил команду (HTTP 2xx без исключения).
        /// ИЗМЕНЕНО: параметры карты передаются явно — раньше был позиционный массив,
        /// в котором индексы легко перепутать; числовой номер вынесен отдельным параметром.
        /// </summary>
        async public Task<bool> BlockedUser(
            bool block,
            string userAddress,
            string cardCode,
            string cardHex,
            string cardTemplate,
            CancellationToken token)
        {
            string MyResult = string.Empty;
            bool completed = false;

            if (string.IsNullOrWhiteSpace(userAddress) || string.IsNullOrWhiteSpace(cardCode))
            {
                Logger.Warning("BlockedUser: некорректные данные карты (пустой адрес или код)");
                return false;
            }

            try
            {
                token.ThrowIfCancellationRequested();

                // ДОБАВЛЕНО (P0.3): XML собирается InnerageCommandBuilder,
                // значения экранируются — данные карты больше не ломают команду.
                string command = InnerageCommandBuilder.BuildCardStateCommand(
                    block,
                    userAddress,
                    cardCode,
                    cardHex,
                    cardTemplate);

                byte[] messageToBytes = Encoding.UTF8.GetBytes(command);

                using (var content = new ByteArrayContent(messageToBytes))
                using (HttpResponseMessage response = await client.PostAsync($"http://{IpAddress}/restApi/v2/User/AddOrUpdate", content, token))
                {
                    // ИЗМЕНЕНО (P2): код и тело ошибки попадают в итоговое сообщение,
                    // которое пишется в лог как Warning.
                    if (!response.IsSuccessStatusCode)
                    {
                        string body = await ReadBodySnippetAsync(response);
                        MyResult = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {body}";
                    }
                    else
                    {
                        string responseBody = await response.Content.ReadAsStringAsync();
                        MyResult = $"{InnerageXmlParser.GetElementText(responseBody, "CommandProgress")}";
                        completed = true;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                MyResult = $"Message :{e.Message}";
            }

            // ИЗМЕНЕНО (пункт 2): успех пишется как Info, сбой — как Warning.
            // Раньше любой исход логировался как Info, и неудачная блокировка была незаметна.
            if (completed)
                Logger.Info($"BlockedUser block={block}, address={userAddress}: {MyResult}");
            else
                Logger.Warning($"BlockedUser block={block}, address={userAddress} не выполнено: {MyResult}");

            return completed;
        }

        /// <summary>Читает тело ответа для диагностики (обрезанное, в одну строку).</summary>
        private static async Task<string> ReadBodySnippetAsync(HttpResponseMessage response)
        {
            try
            {
                return RequestAlcoReader.Snippet(await response.Content.ReadAsStringAsync());
            }
            catch
            {
                return string.Empty;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            client.Dispose();
        }
    }
}