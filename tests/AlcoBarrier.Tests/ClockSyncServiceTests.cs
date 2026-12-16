using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class ClockSyncServiceTests
    {
        [Fact]
        public async Task Synchronize_SetsTimeWhenDriftIsSignificant()
        {
            using (var temp = new TempDirectory())
            {
                SettingsDB settingsDb = CreateSettingsDb(temp);
                var reader = new FakeAlcoReader
                {
                    Handler = (request, token) =>
                    {
                        if (request.Contains("getStat"))
                            return Task.FromResult("{\"AnalyzerStat\":{\"Code\":4}}");

                        if (request.Contains("getTime"))
                        {
                            DateTime deviceTime = DateTime.Now.AddMinutes(-10);
                            return Task.FromResult(DeviceTimeJson(deviceTime));
                        }

                        if (request.Contains("setTime"))
                            return Task.FromResult("{\"Result\":\"Ok\"}");

                        return Task.FromResult<string>(null);
                    }
                };
                AlcoDeviceContext[] devices = { CreateDevice("10.0.0.1", reader) };
                var clockOffsets = new DeviceClockRegistry();

                using (var service = new ClockSyncService(settingsDb, () => devices, clockOffsets))
                {
                    await service.SynchronizeAsync(CancellationToken.None);
                }

                Assert.Equal(3, reader.Commands.Count);
                Assert.Contains("getStat", reader.Commands[0]);
                Assert.Contains("getTime", reader.Commands[1]);
                Assert.Contains("setTime", reader.Commands[2]);
                Assert.True(clockOffsets.TryGetOffset("10.0.0.1", out TimeSpan offset));
                Assert.Equal(TimeSpan.Zero, offset);
            }
        }

        [Fact]
        public async Task Synchronize_DoesNotSetTimeWhenDriftIsSmall()
        {
            using (var temp = new TempDirectory())
            {
                SettingsDB settingsDb = CreateSettingsDb(temp);
                var reader = new FakeAlcoReader
                {
                    Handler = (request, token) =>
                    {
                        if (request.Contains("getStat"))
                            return Task.FromResult("{\"AnalyzerStat\":{\"Code\":4}}");

                        if (request.Contains("getTime"))
                            return Task.FromResult(DeviceTimeJson(DateTime.Now.AddSeconds(30)));

                        if (request.Contains("setTime"))
                            return Task.FromResult("{\"Result\":\"Ok\"}");

                        return Task.FromResult<string>(null);
                    }
                };
                AlcoDeviceContext[] devices = { CreateDevice("10.0.0.1", reader) };
                var clockOffsets = new DeviceClockRegistry();

                using (var service = new ClockSyncService(settingsDb, () => devices, clockOffsets))
                {
                    await service.SynchronizeAsync(CancellationToken.None);
                }

                Assert.Equal(2, reader.Commands.Count);
                Assert.DoesNotContain(reader.Commands, command => command.Contains("setTime"));
                Assert.True(clockOffsets.TryGetOffset("10.0.0.1", out TimeSpan offset));
                Assert.InRange(offset.TotalSeconds, 25, 35);
            }
        }

        [Fact]
        public async Task Synchronize_WhenDisabled_DoesNotTouchDevices()
        {
            using (var temp = new TempDirectory())
            {
                SettingsDB settingsDb = CreateSettingsDb(temp);
                settingsDb.WriteSettingsInner(settingsDb.InnerTable, "127.0.0.1", "", "", "0", "5",
                    SyncDeviceClock: "0");
                var reader = new FakeAlcoReader();
                AlcoDeviceContext[] devices = { CreateDevice("10.0.0.1", reader) };

                using (var service = new ClockSyncService(settingsDb, () => devices))
                {
                    await service.SynchronizeAsync(CancellationToken.None);
                }

                Assert.Empty(reader.Commands);
            }
        }

        private static AlcoDeviceContext CreateDevice(string ip, IAlcoReader reader)
        {
            return new AlcoDeviceContext
            {
                IpAddress = ip,
                Name = ip,
                Reader = reader
            };
        }

        private static string DeviceTimeJson(DateTime time)
        {
            return string.Format(CultureInfo.InvariantCulture,
                "{{\"Year\":{0},\"Month\":{1},\"Day\":{2},\"Hours\":{3},\"Minutes\":{4},\"Seconds\":{5}}}",
                time.Year, time.Month, time.Day, time.Hour, time.Minute, time.Second);
        }

        private static SettingsDB CreateSettingsDb(TempDirectory temp)
        {
            var settingsDb = new SettingsDB("settings") { Path = temp.Path };
            settingsDb.CreateDB();
            return settingsDb;
        }
    }
}
