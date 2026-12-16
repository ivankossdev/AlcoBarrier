using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier.Tests
{
    internal sealed class FakeAlcoReader : IAlcoReader
    {
        public Func<string, CancellationToken, Task<string>> Handler { get; set; }
        public List<string> Commands { get; } = new List<string>();
        public bool Disposed { get; private set; }

        public Task<string> GetRequestCmd(string request, CancellationToken token)
        {
            Commands.Add(request);
            if (Handler == null)
                return Task.FromResult<string>(null);

            return Handler(request, token);
        }

        public void Dispose()
        {
            Disposed = true;
        }
    }
}
