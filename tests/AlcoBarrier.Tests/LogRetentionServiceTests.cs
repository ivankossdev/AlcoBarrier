using System;
using System.Globalization;
using System.IO;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class LogRetentionServiceTests
    {
        [Fact]
        public void Start_DeletesOldLogsAndKeepsFreshLogs()
        {
            using (var temp = new TempDirectory())
            {
                SettingsDB settingsDb = CreateSettingsDb(temp);
                string logsPath = temp.Combine("logs");
                Directory.CreateDirectory(logsPath);

                string oldLog = Path.Combine(logsPath,
                    "alco-" + DateTime.Today.AddDays(-31).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
                string freshLog = Path.Combine(logsPath,
                    "alco-" + DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
                File.WriteAllText(oldLog, "old");
                File.WriteAllText(freshLog, "fresh");

                using (var service = new LogRetentionService(settingsDb, logsPath, days => { }))
                {
                    service.Start();
                }

                Assert.False(File.Exists(oldLog));
                Assert.True(File.Exists(freshLog));
            }
        }

        [Fact]
        public void Start_WhenRetentionDisabled_DoesNotDeleteLogs()
        {
            using (var temp = new TempDirectory())
            {
                SettingsDB settingsDb = CreateSettingsDb(temp);
                settingsDb.WriteSettingsInner(settingsDb.InnerTable, "127.0.0.1", "", "", "0", "5",
                    LogRetentionDays: "0");

                string logsPath = temp.Combine("logs");
                Directory.CreateDirectory(logsPath);

                string oldLog = Path.Combine(logsPath,
                    "alco-" + DateTime.Today.AddDays(-31).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
                File.WriteAllText(oldLog, "old");

                using (var service = new LogRetentionService(settingsDb, logsPath, days => { }))
                {
                    service.Start();
                }

                Assert.True(File.Exists(oldLog));
            }
        }

        [Fact]
        public void ApplySettings_UsesNewRetentionImmediately()
        {
            using (var temp = new TempDirectory())
            {
                SettingsDB settingsDb = CreateSettingsDb(temp);
                settingsDb.WriteSettingsInner(settingsDb.InnerTable, "127.0.0.1", "", "", "0", "5",
                    LogRetentionDays: "0");

                string logsPath = temp.Combine("logs");
                Directory.CreateDirectory(logsPath);
                string oldLog = Path.Combine(logsPath,
                    "alco-" + DateTime.Today.AddDays(-31).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
                File.WriteAllText(oldLog, "old");

                using (var service = new LogRetentionService(settingsDb, logsPath, days => { }))
                {
                    service.Start();
                    Assert.True(File.Exists(oldLog));

                    settingsDb.ReWriteSettingsInner(settingsDb.InnerTable, "127.0.0.1", "", "", "0", "5",
                        LogRetentionDays: "30");
                    service.ApplySettings();
                }

                Assert.False(File.Exists(oldLog));
            }
        }

        private static SettingsDB CreateSettingsDb(TempDirectory temp)
        {
            var settingsDb = new SettingsDB("settings") { Path = temp.Path };
            settingsDb.CreateDB();
            return settingsDb;
        }
    }
}
