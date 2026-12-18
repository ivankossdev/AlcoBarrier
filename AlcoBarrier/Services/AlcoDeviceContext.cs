using System.Threading;

namespace AlcoBarrier
{
    /// <summary>
    /// Состояние одного опрашиваемого алкотестера. Перенесено из MainForm.
    /// </summary>
    internal sealed class AlcoDeviceContext
    {
        public string IpAddress;
        public string Name;
        public IAlcoReader Reader;
        public CancellationTokenSource Cts;
        public DeviceCheckpoint Checkpoint;
    }
}
