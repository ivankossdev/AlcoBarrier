using System.IO;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class DataDirectoryTests
    {
        [Fact]
        public void MigrateLegacyDataPath_CopiesDatabasesLogsAndBackups()
        {
            using (var temp = new TempDirectory())
            {
                string source = Path.Combine(temp.Path, "old");
                string target = Path.Combine(temp.Path, "fixed");
                Directory.CreateDirectory(source);
                Directory.CreateDirectory(Path.Combine(source, "logs"));
                Directory.CreateDirectory(Path.Combine(source, "backups"));

                File.WriteAllText(Path.Combine(source, "employees.db"), "employees");
                File.WriteAllText(Path.Combine(source, "employees.db-wal"), "wal");
                File.WriteAllText(Path.Combine(source, "events.db"), "events");
                File.WriteAllText(Path.Combine(source, "loguser-2026-12.db"), "loguser");
                File.WriteAllText(Path.Combine(source, "settings.db"), "old-settings");
                File.WriteAllText(Path.Combine(source, "logs", "alco-2026-12-16.log"), "log");
                File.WriteAllText(Path.Combine(source, "backups", "snapshot.xml"), "snapshot");

                bool migrated = DataDirectory.MigrateLegacyDataPath(source, target, out string message);

                Assert.True(migrated);
                Assert.True(File.Exists(Path.Combine(target, "employees.db")));
                Assert.True(File.Exists(Path.Combine(target, "employees.db-wal")));
                Assert.True(File.Exists(Path.Combine(target, "events.db")));
                Assert.True(File.Exists(Path.Combine(target, "loguser-2026-12.db")));
                Assert.False(File.Exists(Path.Combine(target, "settings.db")));
                Assert.True(File.Exists(Path.Combine(target, "logs", "alco-2026-12-16.log")));
                Assert.True(File.Exists(Path.Combine(target, "backups", "snapshot.xml")));
                Assert.Contains("перенесены", message);
                Assert.True(File.Exists(Path.Combine(source, "employees.db")));
            }
        }

        [Fact]
        public void MigrateLegacyDataPath_DoesNotOverwriteExistingData()
        {
            using (var temp = new TempDirectory())
            {
                string source = Path.Combine(temp.Path, "old");
                string target = Path.Combine(temp.Path, "fixed");
                Directory.CreateDirectory(source);
                Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(source, "employees.db"), "old");
                File.WriteAllText(Path.Combine(target, "employees.db"), "current");

                bool migrated = DataDirectory.MigrateLegacyDataPath(source, target, out string message);

                Assert.False(migrated);
                Assert.Equal("current", File.ReadAllText(Path.Combine(target, "employees.db")));
                Assert.False(File.Exists(Path.Combine(target, "events.db")));
                Assert.Contains("уже есть данные", message);
            }
        }

        [Fact]
        public void MigrateLegacyDataPath_MissingSourceReturnsWarning()
        {
            using (var temp = new TempDirectory())
            {
                string source = Path.Combine(temp.Path, "missing");
                string target = Path.Combine(temp.Path, "fixed");

                bool migrated = DataDirectory.MigrateLegacyDataPath(source, target, out string message);

                Assert.False(migrated);
                Assert.Contains("не найден", message);
                Assert.False(Directory.Exists(target));
            }
        }
    }
}
