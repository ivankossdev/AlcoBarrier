using System;
using System.Threading;
using System.Threading.Tasks;

namespace AlcoBarrier
{
    /// <summary>
    /// Контракт канала команд алкотестера. Позволяет тестировать опрос и
    /// синхронизацию часов без реального устройства.
    /// </summary>
    public interface IAlcoReader : IDisposable
    {
        Task<string> GetRequestCmd(string request, CancellationToken token);
    }
}
