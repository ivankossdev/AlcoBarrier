using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class BlockRetrySchedulerTests
    {
        [Theory]
        [InlineData(1, 5)]
        [InlineData(2, 10)]
        [InlineData(3, 20)]
        [InlineData(4, 40)]
        [InlineData(5, 80)]
        [InlineData(6, 160)]
        [InlineData(7, 300)]
        [InlineData(20, 300)]
        public void CalculateDelaySeconds_UsesExistingBackoff(int failures, int expectedSeconds)
        {
            Assert.Equal(expectedSeconds, BlockRetryScheduler.CalculateDelaySeconds(failures));
        }

        [Fact]
        public async Task ProcessDueEvents_SuccessDeletesEvent()
        {
            using (var temp = new TempDirectory())
            {
                EmloeyesDB employees = CreateEmployeesDb(temp);
                var eventsDb = new EventsDB("events") { Path = temp.Path };
                eventsDb.CreateDB();
                eventsDb.WriteEvent(
                    new[] { "U1", "40452", "1A0000000000000000159E04", "tpl1" },
                    DateTime.Now.AddMinutes(-1));

                var client = new FakeInnerageClient
                {
                    BlockedUserHandler = (block, address, hex, template, token) =>
                    {
                        Assert.True(block);
                        return Task.FromResult(true);
                    }
                };

                using (var scheduler = new BlockRetryScheduler(employees, client,
                           new EventQueue(eventsDb)))
                {
                    await scheduler.ProcessDueEventsAsync(CancellationToken.None);
                }

                Assert.Empty(eventsDb.ReadEventList());
            }
        }

        [Fact]
        public async Task ProcessDueEvents_FailureKeepsEventAndRespectsBackoff()
        {
            using (var temp = new TempDirectory())
            {
                EmloeyesDB employees = CreateEmployeesDb(temp);
                var eventsDb = new EventsDB("events") { Path = temp.Path };
                eventsDb.CreateDB();
                eventsDb.WriteEvent(
                    new[] { "U1", "40452", "1A0000000000000000159E04", "tpl1" },
                    DateTime.Now.AddMinutes(-1));

                int calls = 0;
                var client = new FakeInnerageClient
                {
                    BlockedUserHandler = (block, address, hex, template, token) =>
                    {
                        calls++;
                        return Task.FromResult(false);
                    }
                };

                using (var scheduler = new BlockRetryScheduler(employees, client,
                           new EventQueue(eventsDb)))
                {
                    await scheduler.ProcessDueEventsAsync(CancellationToken.None);
                    await scheduler.ProcessDueEventsAsync(CancellationToken.None);
                }

                Assert.Equal(1, calls);
                Assert.Single(eventsDb.ReadEventList());
            }
        }

        [Fact]
        public async Task ProcessDueEvents_InvalidBlockDateDeletesEvent()
        {
            using (var temp = new TempDirectory())
            {
                EmloeyesDB employees = CreateEmployeesDb(temp);
                var eventsDb = new EventsDB("events") { Path = temp.Path };
                eventsDb.CreateDB();
                eventsDb.WriteEvent(
                    new[] { "U1", "40452", "1A0000000000000000159E04", "tpl1" },
                    DateTime.Now.AddMinutes(-1));

                // Портим blockdate напрямую, как это может прийти из старой базы.
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                           $"Data Source={temp.Path}\\events.db;Default Timeout=5"))
                {
                    connection.Open();
                    using (var command = connection.CreateCommand())
                    {
                        command.CommandText = "UPDATE events SET blockdate = 'not-a-date';";
                        command.ExecuteNonQuery();
                    }
                }

                var client = new FakeInnerageClient();
                using (var scheduler = new BlockRetryScheduler(employees, client,
                           new EventQueue(eventsDb)))
                {
                    await scheduler.ProcessDueEventsAsync(CancellationToken.None);
                }

                Assert.Empty(eventsDb.ReadEventList());
            }
        }

        private static EmloeyesDB CreateEmployeesDb(TempDirectory temp)
        {
            var employees = new EmloeyesDB("employees") { Path = temp.Path };
            employees.CreateDB();
            employees.ReplaceAll(new[]
            {
                new EmployeeCard
                {
                    UserName = "Иван",
                    UserAddress = "U1",
                    CardNumber = "40452",
                    CardData = "1A0000000000000000159E04",
                    CardId = "1",
                    CardTemplate = "tpl1"
                }
            });
            return employees;
        }
    }
}
