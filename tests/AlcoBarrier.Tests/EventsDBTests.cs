using System.Collections.Generic;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class EventsDBTests
    {
        [Fact]
        public void CreateDB_UpgradesLegacyEventsTableWithOperationAndTicks()
        {
            using (var temp = new TempDirectory())
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                           $"Data Source={temp.Path}\\events.db;Default Timeout=5"))
                {
                    connection.Open();
                    using (var command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "CREATE TABLE events " +
                            "(id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, iduser TEXT NOT NULL, " +
                            "code TEXT NOT NULL, hex TEXT NOT NULL, cardtamplate TEXT NOT NULL, " +
                            "date TEXT NOT NULL, blockdate TEXT NOT NULL);" +
                            "INSERT INTO events (iduser, code, hex, cardtamplate, date, blockdate) " +
                            "VALUES ('U1', '40452', '1A0000000000000000159E04', 'tpl1', " +
                            "'2026-12-02 10:00:00', '2026-12-02 10:00:00');";
                        command.ExecuteNonQuery();
                    }
                }

                var eventsDb = new EventsDB("events") { Path = temp.Path };
                eventsDb.CreateDB();

                List<string[]> rows = eventsDb.ReadEventList();
                Assert.Single(rows);
                Assert.Equal(CardActions.Block, rows[0][7]);
                Assert.Equal("0", rows[0][8]);
                Assert.Equal(0, eventsDb.GetLastMeasurementTicks("40452"));
            }
        }
    }
}
