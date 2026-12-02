using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    // ИЗМЕНЕНО (этап C1): реализует IDisposable, HttpClient с таймаутом,
    // HttpResponseMessage в using. Убран неиспользуемый using Newtonsoft.Json.
    public class RequestAlcoReader : IDisposable
    {
        private readonly HttpClient client;
        private readonly string IpAddress;
        private bool _disposed;

        // ИЗМЕНЕНО (P2): ошибки транспорта и разбора логируются один раз на серию,
        // а не на каждый опрос (он идёт каждые 250 мс).
        private bool _transportErrorLogged;
        private bool _parseErrorLogged;

        public RequestAlcoReader(string ip)
        {
            IpAddress = ip;
            client = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(10)
            };
        }

        async public Task<string> GetRequestCmd(string request)
        {
            return await GetRequestCmd(request, CancellationToken.None);
        }

        async public Task<string> GetRequestCmd(string request, CancellationToken token)
        {
            string responseBody;
            try
            {
                byte[] messageToBytes = Encoding.UTF8.GetBytes(request);

                using (var content = new ByteArrayContent(messageToBytes))
                using (HttpResponseMessage response = await client.PostAsync(
                           $"http://{IpAddress}:443/cmd", content, token))
                {
                    // ИЗМЕНЕНО (P2): вместо EnsureSuccessStatusCode читаем тело ошибки —
                    // по нему видно, что именно ответило устройство.
                    if (!response.IsSuccessStatusCode)
                    {
                        string body = await ReadBodySnippetAsync(response);
                        throw new HttpRequestException(
                            $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}: {body}");
                    }

                    responseBody = await response.Content.ReadAsStringAsync();
                }

                _transportErrorLogged = false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Отмена при закрытии приложения — не транспортная ошибка.
                throw;
            }
            catch (Exception e)
            {
                if (!_transportErrorLogged)
                {
                    _transportErrorLogged = true;
                    Logger.Warning($"AlcoReader {Snippet(request, 120)}: {e.Message}");
                }

                responseBody = $"Message :{e.Message}";
            }

            return GetNode(responseBody);
        }

        protected string GetNode(string responseBody)
        {
            try
            {
                JsonNode forecastNode = JsonNode.Parse(responseBody);
                var options = new JsonSerializerOptions { WriteIndented = true };
                _parseErrorLogged = false;
                return forecastNode.ToJsonString(options);
            }
            catch (Exception e)
            {
                // Строка "Message :..." — это уже ошибка транспорта, её повторно не логируем.
                bool transportFailure = responseBody != null &&
                                        responseBody.StartsWith("Message :", StringComparison.Ordinal);

                if (!transportFailure && !_parseErrorLogged)
                {
                    _parseErrorLogged = true;
                    Logger.Warning($"AlcoReader: ответ не является JSON ({Snippet(responseBody)}): {e.Message}");
                }
            }

            return responseBody;
        }

        private static async Task<string> ReadBodySnippetAsync(HttpResponseMessage response)
        {
            try
            {
                return Snippet(await response.Content.ReadAsStringAsync());
            }
            catch
            {
                return string.Empty;
            }
        }

        internal static string Snippet(string text, int max = 300)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            string oneLine = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return oneLine.Length <= max ? oneLine : oneLine.Substring(0, max) + "…";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            client.Dispose();
        }
    }
}
