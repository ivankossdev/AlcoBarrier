using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class AlcoDevicePoolCheckpointTests
    {
        [Fact]
        public void Constructor_LoadsCheckpointFromSettings()
        {
            using (var fixture = new PoolFixture())
            {
                fixture.SettingsDb.SaveAlcoDevices(new[]
                {
                    new AlcoDeviceSetting { IpAddress = "10.0.0.1" }
                });
                fixture.SettingsDb.SetAlcoDeviceCheckpoint("10.0.0.1", "42");

                AlcoDevicePool pool = fixture.CreatePool();
                try
                {
                    Assert.Equal("42", pool.GetDeviceSnapshot()[0].Checkpoint.Value);
                }
                finally
                {
                    pool.StopAll();
                }
            }
        }

        [Fact]
        public void SavedCheckpoint_IsLoadedAfterRestart()
        {
            using (var fixture = new PoolFixture())
            {
                fixture.SettingsDb.SaveAlcoDevices(new[]
                {
                    new AlcoDeviceSetting { IpAddress = "10.0.0.1" }
                });

                AlcoDevicePool pool = fixture.CreatePool();
                try
                {
                    AlcoDeviceContext context = pool.GetDeviceSnapshot()[0];
                    Assert.True(context.Checkpoint.SaveIfChanged("43"));
                }
                finally
                {
                    pool.StopAll();
                }

                Assert.Equal("43", fixture.SettingsDb.GetAlcoDeviceCheckpoint("10.0.0.1"));

                AlcoDevicePool restarted = fixture.CreatePool();
                try
                {
                    Assert.Equal("43", restarted.GetDeviceSnapshot()[0].Checkpoint.Value);
                }
                finally
                {
                    restarted.StopAll();
                }
            }
        }

        [Fact]
        public void Restart_ReusesCheckpointStateForExistingDevice()
        {
            using (var fixture = new PoolFixture())
            {
                fixture.SettingsDb.SaveAlcoDevices(new[]
                {
                    new AlcoDeviceSetting { IpAddress = "10.0.0.1" }
                });

                AlcoDevicePool pool = fixture.CreatePool();
                DeviceCheckpoint first = pool.GetDeviceSnapshot()[0].Checkpoint;

                using (var cts = new CancellationTokenSource())
                {
                    try
                    {
                        pool.Restart(cts.Token);
                        Assert.Same(first, pool.GetDeviceSnapshot()[0].Checkpoint);
                    }
                    finally
                    {
                        cts.Cancel();
                        pool.StopAll();
                    }
                }
            }
        }

        [Fact]
        public async Task Polling_UsesInMemoryCheckpoint_NotSettingsDb()
        {
            using (var fixture = new PoolFixture())
            {
                fixture.SettingsDb.SaveAlcoDevices(new[]
                {
                    new AlcoDeviceSetting { IpAddress = "10.0.0.1" }
                });
                fixture.SettingsDb.SetAlcoDeviceCheckpoint("10.0.0.1", "42");

                var reader = new FakeAlcoReader();
                int getLogInfCalls = 0;
                var secondCall = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                reader.Handler = (request, token) =>
                {
                    if (request.Contains("getLogInf"))
                    {
                        if (Interlocked.Increment(ref getLogInfCalls) == 2)
                            secondCall.TrySetResult(true);

                        return Task.FromResult("{\"LastRecord\":{\"MemAddr\":\"42\"}}");
                    }

                    return Task.FromResult<string>(null);
                };

                AlcoDevicePool pool = fixture.CreatePool(ip => reader);
                fixture.SettingsDb.SetAlcoDeviceCheckpoint("10.0.0.1", "99");

                using (var cts = new CancellationTokenSource())
                {
                    try
                    {
                        pool.StartPolling(cts.Token);

                        Task finished = await Task.WhenAny(secondCall.Task, Task.Delay(3000));
                        Assert.Same(secondCall.Task, finished);
                        Assert.Equal("99",
                            fixture.SettingsDb.GetAlcoDeviceCheckpoint("10.0.0.1"));
                    }
                    finally
                    {
                        cts.Cancel();
                        pool.StopAll();
                    }
                }
            }
        }

        private sealed class PoolFixture : IDisposable
        {
            private readonly TempDirectory _temp;
            private readonly MeasurementProcessor _processor;
            private readonly DeviceHealthMonitor _healthMonitor;

            public PoolFixture()
            {
                _temp = new TempDirectory();
                SettingsDb = new SettingsDB("settings") { Path = _temp.Path };
                SettingsDb.CreateDB();

                var employees = new EmloeyesDB("employees") { Path = _temp.Path };
                employees.CreateDB();
                var eventsDb = new EventsDB("events") { Path = _temp.Path };
                eventsDb.CreateDB();
                var logUsersStore = new LogUsersStore(_temp.Path);
                var myJson = new MyJson(_temp.Path);
                var eventQueue = new EventQueue(eventsDb);
                var client = new FakeInnerageClient();
                _processor = new MeasurementProcessor(myJson, logUsersStore, employees, client, eventQueue);
                _healthMonitor = new DeviceHealthMonitor(client);
            }

            public SettingsDB SettingsDb { get; }

            public AlcoDevicePool CreatePool(Func<string, IAlcoReader> readerFactory = null)
            {
                return new AlcoDevicePool(SettingsDb, _processor, _healthMonitor,
                    readerFactory ?? (ip => new FakeAlcoReader()));
            }

            public void Dispose()
            {
                _healthMonitor.Dispose();
                _temp.Dispose();
            }
        }
    }
}
