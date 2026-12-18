using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    public class RequestInner : IInnerageClient, IDisposable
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
                        Logger.Warning($"Innerage [{IpAddress}] SystemInfo: HTTP {(int)response.StatusCode} {response.ReasonPhrase}; тело: {body}");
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
                Logger.Warning($"Innerage [{IpAddress}] SystemInfo: {ExceptionText.Describe(e)}");
                MyResult = $"Message :{e.Message}";
            }
            return MyResult;
        }

        /// <summary>
        /// Тихая проверка доступности для watchdog: null — успех, иначе текст ошибки.
        /// В отличие от GetSystemInfo не пишет предупреждение на каждую проверку.
        /// </summary>
        public async Task<string> CheckAvailabilityAsync(CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();

                using (HttpResponseMessage response = await client.GetAsync(
                           $"http://{IpAddress}/restApi/v2/SystemInfo", token))
                {
                    if (response.IsSuccessStatusCode)
                        return null;

                    return $"[{IpAddress}] HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                return $"[{IpAddress}] {ExceptionText.Describe(e)}";
            }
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
            var warnings = new List<string>();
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
                        Logger.Warning($"GetDictUsers [{IpAddress}]: превышено 50 страниц, синхронизация прервана");
                        return null;
                    }

                    string responseBody;
                    using (HttpResponseMessage response = await client.GetAsync(url, token))
                    {
                        // ИЗМЕНЕНО (P2): не-2xx — логируем код и тело и не перезаписываем базу.
                        if (!response.IsSuccessStatusCode)
                        {
                            string body = await ReadBodySnippetAsync(response);
                            Logger.Warning($"GetDictUsers [{IpAddress}]: HTTP {(int)response.StatusCode} {response.ReasonPhrase} " +
                                           $"(страница {page}); тело: {body}");
                            return null;
                        }

                        responseBody = await response.Content.ReadAsStringAsync();
                    }

                    UsersParseResult pageResult = await Task.Run(
                        () => InnerageXmlParser.ParseUserCards(responseBody), token);

                    if (!pageResult.XmlParsed || !pageResult.StructureFound)
                    {
                        Logger.Warning($"GetDictUsers [{IpAddress}]: страница {page} не разобрана: " +
                                       $"{pageResult.Error ?? pageResult.Warning}");
                        return null;
                    }

                    if (pageResult.UsersSeen == 0)
                    {
                        // Innerage отдаёт NextPageUrl даже для пустой страницы,
                        // поэтому конец списка — именно нулевое число пользователей.
                        break;
                    }

                    if (!string.IsNullOrEmpty(pageResult.Warning))
                        warnings.Add($"страница {page}: {pageResult.Warning}");

                    if (pageResult.Cards != null)
                        allCards.AddRange(pageResult.Cards);

                    url = InnerageXmlParser.GetNextPageUrl(responseBody);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException e)
            {
                // HttpClient.Timeout тоже приходит как OperationCanceledException,
                // но токен приложения при этом не отменён — это таймаут, а не закрытие.
                Logger.Warning($"GetDictUsers [{IpAddress}]: таймаут запроса Innerage " +
                               $"({client.Timeout.TotalSeconds:0} с): {ExceptionText.Describe(e)}");
                return null;
            }
            catch (Exception e)
            {
                Logger.Warning($"GetDictUsers [{IpAddress}] failed: {ExceptionText.Describe(e)}");
                return null;
            }

            return new UsersParseResult
            {
                XmlParsed = true,
                StructureFound = true,
                Cards = allCards,
                Warning = warnings.Count == 0 ? null : string.Join("; ", warnings)
            };
        }

        /// <summary>
        /// Блокирует (block = true, State=Unused) или разблокирует (block = false, State=Active) карту.
        /// ИЗМЕНЕНО: перед изменением забираем полный XML пользователя по Address и меняем
        /// состояние только нужной карты. Раньше отправлялся один &lt;Card&gt;, и Integriti
        /// заменял им весь набор карт пользователя — остальные карты удалялись.
        /// </summary>
        async public Task<bool> BlockedUser(
            bool block,
            string userAddress,
            string cardHex,
            string fallbackCardTemplate,
            CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(userAddress) || string.IsNullOrWhiteSpace(cardHex))
            {
                Logger.Warning($"BlockedUser [{IpAddress}]: некорректные данные карты (пустой адрес или CardData)");
                return false;
            }

            try
            {
                token.ThrowIfCancellationRequested();

                string responseBody = await GetUserFullXmlAsync(userAddress, token);
                if (responseBody == null)
                    return false;

                InnerageXmlParser.TryGetCardSnapshot(responseBody, cardHex,
                    out _, out string beforeSignature, out int beforeCount, out _);
                string othersBefore = InnerageXmlParser.GetOtherCardsStateSignature(responseBody, cardHex);

                if (!InnerageXmlParser.TryBuildCardStateUpdate(
                        responseBody, cardHex, block, fallbackCardTemplate,
                        out string updatedUserXml, out string error))
                {
                    Logger.Warning($"BlockedUser [{IpAddress}] block={block}, address={userAddress}: {error}");
                    return false;
                }

                // Аудит: сохраняем исходный XML до изменения (ошибка аудита не отменяет блокировку).
                AuditStore.SaveUserSnapshot(userAddress, block ? "block" : "unblock", responseBody);

                using (var content = new ByteArrayContent(Encoding.UTF8.GetBytes(updatedUserXml)))
                using (HttpResponseMessage response = await client.PostAsync(
                           $"http://{IpAddress}/restApi/v2/User/AddOrUpdate", content, token))
                {
                    string body = await response.Content.ReadAsStringAsync();

                    if (!response.IsSuccessStatusCode)
                    {
                        Logger.Warning($"BlockedUser [{IpAddress}] block={block}, address={userAddress} не выполнено: " +
                                       $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}: " +
                                       $"{RequestAlcoReader.Snippet(body)}");
                        return false;
                    }
                }

                // Пост-проверка: Integriti может ответить 200, но не применить State
                // (например, если в <Card> передан атрибут ID).
                string verifyBody = await GetUserFullXmlAsync(userAddress, token);
                if (verifyBody == null)
                {
                    Logger.Warning($"BlockedUser [{IpAddress}] block={block}, address={userAddress}: " +
                                   "не удалось перечитать карту для проверки");
                    return false;
                }

                if (!InnerageXmlParser.TryGetCardSnapshot(verifyBody, cardHex,
                        out string afterState, out string afterSignature, out int afterCount,
                        out string snapshotError))
                {
                    Logger.Error($"BlockedUser [{IpAddress}] block={block}, address={userAddress}: " +
                                 $"пост-проверка не удалась: {snapshotError}");
                    return false;
                }

                string expectedState = block ? "Unused" : "Active";
                if (!string.Equals(afterState, expectedState, StringComparison.OrdinalIgnoreCase))
                {
                    Logger.Error($"BlockedUser [{IpAddress}] block={block}, address={userAddress}: " +
                                 $"State={afterState}, ожидался {expectedState} — блокировка не применена");
                    return false;
                }

                if (beforeCount > 0 && afterCount < beforeCount)
                {
                    Logger.Error($"BlockedUser [{IpAddress}] block={block}, address={userAddress}: " +
                                 $"карт было {beforeCount}, стало {afterCount} — потеря карт!");
                    return false;
                }

                bool cardFieldsChanged = !string.IsNullOrEmpty(beforeSignature) &&
                                         !string.Equals(beforeSignature, afterSignature,
                                             StringComparison.Ordinal);
                if (cardFieldsChanged)
                {
                    Logger.Error($"BlockedUser [{IpAddress}] block={block}, address={userAddress}: " +
                                 "после обновления изменились поля карты " +
                                 $"(до: {beforeSignature}; после: {afterSignature})");
                }

                string othersAfter = InnerageXmlParser.GetOtherCardsStateSignature(verifyBody, cardHex);
                if (!string.IsNullOrEmpty(othersBefore) &&
                    !string.Equals(othersBefore, othersAfter, StringComparison.Ordinal))
                {
                    Logger.Error($"BlockedUser [{IpAddress}] block={block}, address={userAddress}: " +
                                 "изменились состояния других карт пользователя " +
                                 $"(до: {othersBefore}; после: {othersAfter})");
                    return false;
                }

                if (cardFieldsChanged)
                    return false;

                Logger.Info($"BlockedUser [{IpAddress}] block={block}, address={userAddress}: State={afterState}");
                return true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                Logger.Warning($"BlockedUser [{IpAddress}] block={block}, address={userAddress} не выполнено: " +
                               ExceptionText.Describe(e));
                return false;
            }
        }

        private async Task<string> GetUserFullXmlAsync(string userAddress, CancellationToken token)
        {
            string url = $"http://{IpAddress}/restApi/v2/User/User?FullObject=True" +
                         $"&Address={Uri.EscapeDataString(userAddress)}";

            using (HttpResponseMessage response = await client.GetAsync(url, token))
            {
                if (!response.IsSuccessStatusCode)
                {
                    string body = await ReadBodySnippetAsync(response);
                    Logger.Warning($"BlockedUser [{IpAddress}]: GET {userAddress} — HTTP {(int)response.StatusCode} " +
                                   $"{response.ReasonPhrase}: {body}");
                    return null;
                }

                return await response.Content.ReadAsStringAsync();
            }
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