using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    /// <summary>
    /// Контракт клиента Innerage. Позволяет сервисам зависеть от операций,
    /// а не от конкретного HTTP-класса, и подменять его в тестах.
    /// </summary>
    public interface IInnerageClient
    {
        Task<string> GetSystemInfo(CancellationToken token);

        Task<string> CheckAvailabilityAsync(CancellationToken token);

        Task<UsersParseResult> GetDictUsers(CancellationToken token);

        Task<bool> BlockedUser(
            bool block,
            string userAddress,
            string cardHex,
            string fallbackCardTemplate,
            CancellationToken token);
    }
}
