using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class MeasurementProcessorTests
    {
        private const string PositiveMeasurementWithCard =
            "{\"Records\":[{\"MemAddr\":101,\"Date\":\"2026-12-02\",\"Time\":\"10:00:00\"," +
            "\"Code\":5,\"Result\":1.10,\"WiegandLSB\":40452}]}";

        private const string ZeroMeasurementWithCard =
            "{\"Records\":[{\"MemAddr\":102,\"Date\":\"2026-12-02\",\"Time\":\"10:05:00\"," +
            "\"Code\":4,\"Result\":0.00,\"WiegandLSB\":40452}]}";

        private const string ZeroMeasurementEarlierClock =
            "{\"Records\":[{\"MemAddr\":103,\"Date\":\"2026-12-02\",\"Time\":\"09:58:00\"," +
            "\"Code\":4,\"Result\":0.00,\"WiegandLSB\":40452}]}";

        private const string PositiveMeasurementWithWiegandPrefix =
            "{\"Records\":[{\"MemAddr\":105,\"Date\":\"2026-12-02\",\"Time\":\"10:15:00\"," +
            "\"Code\":5,\"Result\":1.10,\"WiegandLSB\":80904}]}";

        private const string PositiveMeasurementUnknownCard =
            "{\"Records\":[{\"MemAddr\":106,\"Date\":\"2026-12-02\",\"Time\":\"10:20:00\"," +
            "\"Code\":5,\"Result\":1.10,\"WiegandLSB\":99999}]}";

        private const string ZeroMeasurementUnknownCard =
            "{\"Records\":[{\"MemAddr\":107,\"Date\":\"2026-12-02\",\"Time\":\"10:25:00\"," +
            "\"Code\":4,\"Result\":0.00,\"WiegandLSB\":99999}]}";

        [Fact]
        public async Task PositiveMeasurement_BlocksCardAndReportsRowAfterLogWrite()
        {
            using (var temp = new TempDirectory())
            {
                MeasurementEnvironment env = CreateEnvironment(temp);
                bool? blockedValue = null;
                int rowsInLogWhenEventRaised = -1;
                var received = new List<MeasurementReceivedEventArgs>();

                env.Processor.MeasurementReceived += (sender, args) =>
                {
                    received.Add(args);
                    rowsInLogWhenEventRaised = env.LogUsersStore.ReadRows().Count;
                };
                env.Client.BlockedUserHandler = (block, address, hex, template, token) =>
                {
                    blockedValue = block;
                    return Task.FromResult(true);
                };

                await env.Processor.ProcessAsync(PositiveMeasurementWithCard, "10.0.0.1",
                    CancellationToken.None);

                Assert.Single(received);
                Assert.Equal("10.0.0.1", received[0].DeviceIp);
                Assert.Equal("1.10 мг/л", received[0].Promille);
                Assert.NotNull(blockedValue);
                Assert.True(blockedValue.Value);
                Assert.Equal(1, rowsInLogWhenEventRaised);
                Assert.Single(env.LogUsersStore.ReadRows());
            }
        }

        [Fact]
        public async Task DuplicateMeasurement_OnRetry_DoesNotRaiseGridEventAgain()
        {
            using (var temp = new TempDirectory())
            {
                MeasurementEnvironment env = CreateEnvironment(temp);
                int received = 0;
                env.Processor.MeasurementReceived += (sender, args) => received++;
                env.Client.BlockedUserHandler = (block, address, hex, template, token) =>
                    Task.FromResult(true);

                await env.Processor.ProcessAsync(PositiveMeasurementWithCard, "10.0.0.1",
                    CancellationToken.None);
                await env.Processor.ProcessAsync(PositiveMeasurementWithCard, "10.0.0.1",
                    CancellationToken.None);

                Assert.Equal(1, received);
                Assert.Single(env.LogUsersStore.ReadRows());
            }
        }

        [Fact]
        public async Task PositiveMeasurement_WhenBlockFails_CreatesPendingEvent()
        {
            using (var temp = new TempDirectory())
            {
                MeasurementEnvironment env = CreateEnvironment(temp);
                bool? blockedValue = null;
                int calls = 0;

                env.Client.BlockedUserHandler = (block, address, hex, template, token) =>
                {
                    blockedValue = block;
                    calls++;
                    return Task.FromResult(false);
                };

                await env.Processor.ProcessAsync(PositiveMeasurementWithCard, "10.0.0.1",
                    CancellationToken.None);

                Assert.Equal(1, calls);
                Assert.True(blockedValue.Value);
                List<string[]> events = env.EventsDb.ReadEventList();
                Assert.Single(events);
                Assert.Equal("40452", events[0][1]);
                Assert.Equal("1A0000000000000000159E04", events[0][2]);
                Assert.Equal(CardActions.Block, events[0][7]);
                Assert.True(long.TryParse(events[0][8], out long measuredTicks) && measuredTicks > 0);
            }
        }

        [Fact]
        public async Task PendingEvent_UsesStableWiegandIdentity()
        {
            using (var temp = new TempDirectory())
            {
                MeasurementEnvironment env = CreateEnvironment(temp);
                env.Client.BlockedUserHandler = (block, address, hex, template, token) =>
                    Task.FromResult(false);

                // 80904 >> 1 = 40452 — сотрудник находится по второму кандидату,
                // а устойчивым идентификатором остаётся полный Wiegand-код.
                await env.Processor.ProcessAsync(PositiveMeasurementWithWiegandPrefix, "10.0.0.1",
                    CancellationToken.None);

                List<string[]> events = env.EventsDb.ReadEventList();
                Assert.Single(events);
                Assert.Equal("80904", events[0][1]);
                Assert.Equal("1A0000000000000000159E04", events[0][2]);
                Assert.Equal(CardActions.Block, events[0][7]);
            }
        }

        [Fact]
        public async Task UnknownCard_PositiveMeasurement_CreatesPendingEvent()
        {
            using (var temp = new TempDirectory())
            {
                MeasurementEnvironment env = CreateEnvironment(temp);
                int innerageCalls = 0;
                env.Client.BlockedUserHandler = (block, address, hex, template, token) =>
                {
                    innerageCalls++;
                    return Task.FromResult(true);
                };

                await env.Processor.ProcessAsync(PositiveMeasurementUnknownCard, "10.0.0.1",
                    CancellationToken.None);

                Assert.Equal(0, innerageCalls);
                List<string[]> events = env.EventsDb.ReadEventList();
                Assert.Single(events);
                Assert.Equal("99999", events[0][1]);
                Assert.Equal(CardActions.PendingHex("99999"), events[0][2]);
                Assert.Equal(CardActions.Block, events[0][7]);
                Assert.True(long.TryParse(events[0][8], out long measuredTicks) &&
                            measuredTicks > 0);
                Assert.Equal(measuredTicks,
                    env.EventsDb.GetLastMeasurementTicks("99999"));
            }
        }

        [Fact]
        public async Task UnknownCard_ZeroMeasurement_CreatesPendingUnblockEvent()
        {
            using (var temp = new TempDirectory())
            {
                MeasurementEnvironment env = CreateEnvironment(temp);
                int innerageCalls = 0;
                env.Client.BlockedUserHandler = (block, address, hex, template, token) =>
                {
                    innerageCalls++;
                    return Task.FromResult(true);
                };

                await env.Processor.ProcessAsync(ZeroMeasurementUnknownCard, "10.0.0.1",
                    CancellationToken.None);

                Assert.Equal(0, innerageCalls);
                List<string[]> events = env.EventsDb.ReadEventList();
                Assert.Single(events);
                Assert.Equal("99999", events[0][1]);
                Assert.Equal(CardActions.PendingHex("99999"), events[0][2]);
                Assert.Equal(CardActions.Unblock, events[0][7]);
            }
        }

        [Fact]
        public async Task ZeroMeasurement_WhenUnblockFails_ReplacesPendingBlockWithUnblockEvent()
        {
            using (var temp = new TempDirectory())
            {
                MeasurementEnvironment env = CreateEnvironment(temp);
                var calls = new List<bool>();
                env.Client.BlockedUserHandler = (block, address, hex, template, token) =>
                {
                    calls.Add(block);
                    return Task.FromResult(false);
                };

                await env.Processor.ProcessAsync(PositiveMeasurementWithCard, "10.0.0.1",
                    CancellationToken.None);
                await env.Processor.ProcessAsync(ZeroMeasurementWithCard, "10.0.0.1",
                    CancellationToken.None);

                Assert.Equal(new[] { true, false }, calls);
                List<string[]> events = env.EventsDb.ReadEventList();
                Assert.Single(events);
                Assert.Equal(CardActions.Unblock, events[0][7]);
                Assert.True(long.TryParse(events[0][8], out long measuredTicks) && measuredTicks > 0);
            }
        }

        [Fact]
        public async Task ConcurrentMeasurements_ForSameCard_AreSerialized()
        {
            using (var temp = new TempDirectory())
            {
                MeasurementEnvironment env = CreateEnvironment(temp);
                var calls = new System.Collections.Concurrent.ConcurrentBag<bool>();
                var unblockEntered = new TaskCompletionSource<bool>();
                var releaseUnblock = new TaskCompletionSource<bool>();
                env.Client.BlockedUserHandler = async (block, address, hex, template, token) =>
                {
                    calls.Add(block);
                    if (!block)
                    {
                        unblockEntered.TrySetResult(true);
                        await releaseUnblock.Task;
                    }

                    return true;
                };

                Task zeroTask = env.Processor.ProcessAsync(ZeroMeasurementWithCard, "10.0.0.1",
                    CancellationToken.None);
                await unblockEntered.Task;

                Task positiveTask = env.Processor.ProcessAsync(PositiveMeasurementWithCard,
                    "10.0.0.1", CancellationToken.None);
                await Task.Delay(200);

                Assert.Single(calls);

                releaseUnblock.SetResult(true);
                await Task.WhenAll(zeroTask, positiveTask);

                Assert.Single(calls);
                Assert.All(calls, block => Assert.False(block));
            }
        }

        [Fact]
        public async Task OlderMeasurement_AfterNewerZero_DoesNotBlockCard()
        {
            using (var temp = new TempDirectory())
            {
                MeasurementEnvironment env = CreateEnvironment(temp);
                var calls = new List<bool>();
                env.Client.BlockedUserHandler = (block, address, hex, template, token) =>
                {
                    calls.Add(block);
                    return Task.FromResult(true);
                };

                await env.Processor.ProcessAsync(ZeroMeasurementWithCard, "10.0.0.1",
                    CancellationToken.None);
                await env.Processor.ProcessAsync(PositiveMeasurementWithCard, "10.0.0.1",
                    CancellationToken.None);

                Assert.Single(calls);
                Assert.False(calls[0]);
            }
        }

        [Fact]
        public async Task KnownClockOffsets_NormalizeMeasurementTimeAcrossDevices()
        {
            using (var temp = new TempDirectory())
            {
                var clockOffsets = new DeviceClockRegistry();
                clockOffsets.SetOffset("10.0.0.1", TimeSpan.FromMinutes(5));
                clockOffsets.SetOffset("10.0.0.2", TimeSpan.FromMinutes(-5));
                MeasurementEnvironment env = CreateEnvironment(temp, clockOffsets);
                var calls = new List<bool>();
                env.Client.BlockedUserHandler = (block, address, hex, template, token) =>
                {
                    calls.Add(block);
                    return Task.FromResult(true);
                };

                // На устройстве 1 часы спешат на 5 минут, на устройстве 2 отстают на 5.
                // Сырое время zero меньше положительного, но после нормализации — больше.
                await env.Processor.ProcessAsync(PositiveMeasurementWithCard, "10.0.0.1",
                    CancellationToken.None);
                await env.Processor.ProcessAsync(ZeroMeasurementEarlierClock, "10.0.0.2",
                    CancellationToken.None);

                Assert.Equal(new[] { true, false }, calls);
            }
        }

        [Fact]
        public async Task UnknownClockOffset_OrdersByReceiveTime()
        {
            using (var temp = new TempDirectory())
            {
                MeasurementEnvironment env = CreateEnvironment(temp, new DeviceClockRegistry());
                var calls = new List<bool>();
                env.Client.BlockedUserHandler = (block, address, hex, template, token) =>
                {
                    calls.Add(block);
                    return Task.FromResult(true);
                };

                await env.Processor.ProcessAsync(ZeroMeasurementWithCard, "10.0.0.1",
                    CancellationToken.None);
                await env.Processor.ProcessAsync(PositiveMeasurementWithCard, "10.0.0.1",
                    CancellationToken.None);

                Assert.Equal(new[] { false, true }, calls);
            }
        }

        [Fact]
        public async Task ZeroMeasurement_CancelsPendingEventsAndUnblocksCard()
        {
            using (var temp = new TempDirectory())
            {
                MeasurementEnvironment env = CreateEnvironment(temp);
                bool? blockedValue = null;

                env.EventsDb.WriteEvent(
                    new[] { "U1", "40452", "1A0000000000000000159E04", "tpl1" },
                    System.DateTime.Now.AddMinutes(-1));
                env.Client.BlockedUserHandler = (block, address, hex, template, token) =>
                {
                    blockedValue = block;
                    return Task.FromResult(true);
                };

                await env.Processor.ProcessAsync(ZeroMeasurementWithCard, "10.0.0.1",
                    CancellationToken.None);

                Assert.NotNull(blockedValue);
                Assert.False(blockedValue.Value);
                Assert.Empty(env.EventsDb.ReadEventList());
                Assert.Single(env.LogUsersStore.ReadRows());
            }
        }

        [Fact]
        public void IsPositiveAndIsZero_ClassifyFormattedValues()
        {
            Assert.True(MeasurementProcessor.IsZeroMeasurement("0.00 мг/л"));
            Assert.False(MeasurementProcessor.IsPositiveMeasurement("0.00 мг/л"));
            Assert.True(MeasurementProcessor.IsPositiveMeasurement("1,10 мг/л"));
            Assert.False(MeasurementProcessor.IsZeroMeasurement("1.10 мг/л"));
            Assert.False(MeasurementProcessor.IsPositiveMeasurement("мусор"));
        }

        private static MeasurementEnvironment CreateEnvironment(TempDirectory temp,
            DeviceClockRegistry clockOffsets = null)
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

            var eventsDb = new EventsDB("events") { Path = temp.Path };
            eventsDb.CreateDB();
            var logUsersStore = new LogUsersStore(temp.Path, "10.0.0.1");
            var myJson = new MyJson(temp.Path);
            var eventQueue = new EventQueue(eventsDb);
            var client = new FakeInnerageClient();
            if (clockOffsets == null)
            {
                clockOffsets = new DeviceClockRegistry();
                clockOffsets.SetOffset("10.0.0.1", TimeSpan.Zero);
            }

            var processor = new MeasurementProcessor(myJson, logUsersStore, employees, client,
                eventQueue, clockOffsets: clockOffsets);

            return new MeasurementEnvironment(employees, eventsDb, logUsersStore, eventQueue,
                client, processor);
        }

        private sealed class MeasurementEnvironment
        {
            public MeasurementEnvironment(EmloeyesDB employees, EventsDB eventsDb,
                LogUsersStore logUsersStore, EventQueue eventQueue, FakeInnerageClient client,
                MeasurementProcessor processor)
            {
                Employees = employees;
                EventsDb = eventsDb;
                LogUsersStore = logUsersStore;
                EventQueue = eventQueue;
                Client = client;
                Processor = processor;
            }

            public EmloeyesDB Employees { get; }
            public EventsDB EventsDb { get; }
            public LogUsersStore LogUsersStore { get; }
            public EventQueue EventQueue { get; }
            public FakeInnerageClient Client { get; }
            public MeasurementProcessor Processor { get; }
        }
    }
}
