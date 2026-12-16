using System;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier.Tests
{
    internal sealed class FakeInnerageClient : IInnerageClient
    {
        public Func<CancellationToken, Task<UsersParseResult>> GetDictUsersHandler { get; set; }
        public Func<CancellationToken, Task<string>> GetSystemInfoHandler { get; set; }
        public Func<CancellationToken, Task<string>> CheckAvailabilityHandler { get; set; }
        public Func<bool, string, string, string, CancellationToken, Task<bool>> BlockedUserHandler { get; set; }

        public int GetDictUsersCalls { get; private set; }

        public Task<string> GetSystemInfo(CancellationToken token)
        {
            if (GetSystemInfoHandler != null)
                return GetSystemInfoHandler(token);

            return Task.FromResult("Innerage");
        }

        public Task<string> CheckAvailabilityAsync(CancellationToken token)
        {
            if (CheckAvailabilityHandler != null)
                return CheckAvailabilityHandler(token);

            return Task.FromResult<string>(null);
        }

        public Task<UsersParseResult> GetDictUsers(CancellationToken token)
        {
            GetDictUsersCalls++;
            if (GetDictUsersHandler != null)
                return GetDictUsersHandler(token);

            return Task.FromResult<UsersParseResult>(null);
        }

        public Task<bool> BlockedUser(bool block, string userAddress, string cardHex,
            string fallbackCardTemplate, CancellationToken token)
        {
            if (BlockedUserHandler != null)
                return BlockedUserHandler(block, userAddress, cardHex, fallbackCardTemplate, token);

            return Task.FromResult(true);
        }
    }
}
