using System;
using System.Threading;

namespace AlcoBarrier
{
    /// <summary>
    /// Очистка дневных логов и снимков аудита. Логика перенесена из MainForm
    /// без изменения интервалов, порядка вызовов и сообщений.
    /// </summary>
    public sealed class LogRetentionService : IDisposable
    {
        private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(24);

        private readonly SettingsDB _settingsDb;
        private readonly string _logsPath;
        private readonly Action<int> _auditCleanup;
        private readonly Timer _timer;

        /// <param name="auditCleanup">
        /// Необязательная подмена очистки аудита для тестов. В рабочем приложении
        /// используется AuditStore.Cleanup.
        /// </param>
        public LogRetentionService(SettingsDB settingsDb, string logsPath,
            Action<int> auditCleanup = null)
        {
            _settingsDb = settingsDb ?? throw new ArgumentNullException(nameof(settingsDb));
            _logsPath = logsPath ?? throw new ArgumentNullException(nameof(logsPath));
            _auditCleanup = auditCleanup ?? (days => AuditStore.Cleanup(days));
            _timer = new Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
        }

        public void Start()
        {
            ApplySettings();

            int intervalMs = (int)CleanupInterval.TotalMilliseconds;
            _timer.Change(intervalMs, intervalMs);
        }

        /// <summary>
        /// Применяет текущий срок хранения сразу, не дожидаясь следующего
        /// суточного срабатывания таймера.
        /// </summary>
        internal void ApplySettings()
        {
            int days = _settingsDb.GetLogRetentionDays();
            Logger.Info(days <= 0
                ? "Логи: автоочистка отключена (LogRetentionDays=0)"
                : $"Логи: хранение {days} дн.");

            CleanupOldLogs(days);
            Logger.Info($"Аудит Integriti: снимки хранятся {AuditStore.RetentionDays} дн.");
            _auditCleanup(AuditStore.RetentionDays);
        }

        private void OnTimer(object state)
        {
            try
            {
                CleanupOldLogs(_settingsDb.GetLogRetentionDays());
                _auditCleanup(AuditStore.RetentionDays);
            }
            catch (Exception ex)
            {
                Logger.Error("LogRetention error", ex);
            }
        }

        private void CleanupOldLogs(int days)
        {
            if (days <= 0)
                return;

            int deleted = Logger.CleanupOldLogs(_logsPath, days);
            if (deleted > 0)
                Logger.Info($"Логи: удалено {deleted} файлов старше {days} дн.");
        }

        public void Dispose()
        {
            _timer.Dispose();
        }
    }
}
