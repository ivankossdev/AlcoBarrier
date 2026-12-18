using System;
using System.IO;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class SQLiteJournalModeTests
    {
        [Fact]
        public void CreateDB_SetsWal_AndRegularReadsDoNotResetJournalMode()
        {
            using (var temp = new TempDirectory())
            {
                var settings = new SettingsDB("settings") { Path = temp.Path };
                settings.CreateDB();
                Assert.Equal("wal", GetJournalMode(temp.Path, "settings"));

                SqliteConnection.ClearAllPools();
                SetJournalMode(temp.Path, "settings", "delete");
                Assert.Equal("delete", GetJournalMode(temp.Path, "settings"));

                settings.GetAlcoDevices();
                Assert.Equal("delete", GetJournalMode(temp.Path, "settings"));

                SqliteConnection.ClearAllPools();
                settings.CreateDB();
                Assert.Equal("wal", GetJournalMode(temp.Path, "settings"));
            }
        }

        private static string GetJournalMode(string directory, string databaseName)
        {
            using (var connection = new SqliteConnection(
                       $"Data Source={Path.Combine(directory, databaseName + ".db")}"))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA journal_mode;";
                    object result = command.ExecuteScalar();
                    return Convert.ToString(result).ToLowerInvariant();
                }
            }
        }

        private static void SetJournalMode(string directory, string databaseName, string mode)
        {
            using (var connection = new SqliteConnection(
                       $"Data Source={Path.Combine(directory, databaseName + ".db")}"))
            {
                connection.Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "PRAGMA journal_mode=" + mode + ";";
                    command.ExecuteNonQuery();
                }
            }
        }
    }
}
