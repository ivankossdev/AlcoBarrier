using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class AlcoDevicePoolTests
    {
        [Fact]
        public void Constructor_LoadsDevicesAndSynchronizesHealthMonitor()
        {
            using (var temp = new TempDirectory())
            {
                var settingsDb = new SettingsDB("settings") { Path = temp.Path };
                settingsDb.CreateDB();
                settingsDb.SaveAlcoDevices(new[]
                {
                    new AlcoDeviceSetting { IpAddress = "10.0.0.1", Name = "Первый" },
                    new AlcoDeviceSetting { IpAddress = "10.0.0.2", Name = "Второй" }
                });

                var employees = new EmloeyesDB("employees") { Path = temp.Path };
                employees.CreateDB();
                var eventsDb = new EventsDB("events") { Path = temp.Path };
                eventsDb.CreateDB();
                var logUsersStore = new LogUsersStore(temp.Path);
                var myJson = new MyJson(temp.Path);
                var eventQueue = new EventQueue(eventsDb);
                var client = new FakeInnerageClient();
                var processor = new MeasurementProcessor(myJson, logUsersStore, employees, client,
                    eventQueue);
                var healthMonitor = new DeviceHealthMonitor(client);
                var createdReaders = new List<FakeAlcoReader>();

                var pool = new AlcoDevicePool(settingsDb, processor, healthMonitor, ip =>
                {
                    var reader = new FakeAlcoReader();
                    createdReaders.Add(reader);
                    return reader;
                });

                AlcoDeviceContext[] devices = pool.GetDeviceSnapshot();
                Assert.Equal(new[] { "10.0.0.1", "10.0.0.2" },
                    devices.Select(d => d.IpAddress));
                Assert.All(devices, device => Assert.NotNull(device.Reader));
                Assert.Equal(new[] { "10.0.0.1", "10.0.0.2" },
                    healthMonitor.GetSnapshot().DeviceAddresses);
                Assert.Equal(2, createdReaders.Count);

                pool.StopAll();

                Assert.Empty(pool.GetDeviceSnapshot());
                Assert.All(createdReaders, reader => Assert.True(reader.Disposed));
                healthMonitor.Dispose();
            }
        }

        [Fact]
        public void StartPolling_CalledTwice_CancelsPreviousPolling()
        {
            using (var temp = new TempDirectory())
            {
                var settingsDb = new SettingsDB("settings") { Path = temp.Path };
                settingsDb.CreateDB();
                settingsDb.SaveAlcoDevices(new[]
                {
                    new AlcoDeviceSetting { IpAddress = "10.0.0.1", Name = "Первый" }
                });
                var employees = new EmloeyesDB("employees") { Path = temp.Path };
                employees.CreateDB();
                var eventsDb = new EventsDB("events") { Path = temp.Path };
                eventsDb.CreateDB();
                var logUsersStore = new LogUsersStore(temp.Path);
                var myJson = new MyJson(temp.Path);
                var client = new FakeInnerageClient();
                var processor = new MeasurementProcessor(myJson, logUsersStore, employees, client,
                    new EventQueue(eventsDb));
                var healthMonitor = new DeviceHealthMonitor(client);
                var pool = new AlcoDevicePool(settingsDb, processor, healthMonitor,
                    ip => new FakeAlcoReader());

                using (var cts = new CancellationTokenSource())
                {
                    pool.StartPolling(cts.Token);
                    CancellationTokenSource first = pool.GetDeviceSnapshot()[0].Cts;

                    pool.StartPolling(cts.Token);
                    CancellationTokenSource second = pool.GetDeviceSnapshot()[0].Cts;

                    Assert.NotSame(first, second);
                    Assert.True(first.IsCancellationRequested);
                }

                pool.StopAll();
                healthMonitor.Dispose();
            }
        }

        [Fact]
        public void StartPolling_WithoutDevices_DoesNotThrow()
        {
            using (var temp = new TempDirectory())
            {
                var settingsDb = new SettingsDB("settings") { Path = temp.Path };
                settingsDb.CreateDB();
                var employees = new EmloeyesDB("employees") { Path = temp.Path };
                employees.CreateDB();
                var eventsDb = new EventsDB("events") { Path = temp.Path };
                eventsDb.CreateDB();
                var logUsersStore = new LogUsersStore(temp.Path);
                var myJson = new MyJson(temp.Path);
                var client = new FakeInnerageClient();
                var processor = new MeasurementProcessor(myJson, logUsersStore, employees, client,
                    new EventQueue(eventsDb));
                var healthMonitor = new DeviceHealthMonitor(client);
                var pool = new AlcoDevicePool(settingsDb, processor, healthMonitor,
                    ip => new FakeAlcoReader());

                using (var cts = new CancellationTokenSource())
                {
                    pool.StartPolling(cts.Token);
                }

                healthMonitor.Dispose();
            }
        }
    }
}
