using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class DeviceHealthMonitorTests
    {
        [Fact]
        public void AlcoHealth_UsesThreeFailureThresholdAndNotifies()
        {
            var events = new List<ConnectionHealthChangedEventArgs>();
            using (var monitor = new DeviceHealthMonitor(new FakeInnerageClient()))
            {
                monitor.HealthChanged += (sender, args) => events.Add(args);
                monitor.SyncDevices(new[] { "10.0.0.1" });
                events.Clear();

                monitor.ReportAlcoHealth("10.0.0.1", false, 1);
                monitor.ReportAlcoHealth("10.0.0.1", false, 2);

                ConnectionHealthSnapshot beforeThreshold = monitor.GetSnapshot();
                Assert.False(beforeThreshold.TryGetAlcoOnline("10.0.0.1", out _));
                Assert.Equal(2, beforeThreshold.GetAlcoFailures("10.0.0.1"));
                Assert.All(events, e => Assert.Null(e.NotificationMessage));

                monitor.ReportAlcoHealth("10.0.0.1", false, 3);

                ConnectionHealthSnapshot offline = monitor.GetSnapshot();
                Assert.True(offline.TryGetAlcoOnline("10.0.0.1", out bool isOnline));
                Assert.False(isOnline);
                Assert.Equal("Нет связи с алкотестером 10.0.0.1.",
                    events[events.Count - 1].NotificationMessage);
                Assert.True(events[events.Count - 1].NotificationIsError);

                monitor.ReportAlcoHealth("10.0.0.1", true, 0);

                ConnectionHealthSnapshot online = monitor.GetSnapshot();
                Assert.True(online.TryGetAlcoOnline("10.0.0.1", out isOnline));
                Assert.True(isOnline);
                Assert.Equal("Связь с алкотестером 10.0.0.1 восстановлена.",
                    events[events.Count - 1].NotificationMessage);
                Assert.False(events[events.Count - 1].NotificationIsError);
            }
        }

        [Fact]
        public void UnknownDevice_IsIgnored()
        {
            var events = new List<ConnectionHealthChangedEventArgs>();
            using (var monitor = new DeviceHealthMonitor(new FakeInnerageClient()))
            {
                monitor.HealthChanged += (sender, args) => events.Add(args);
                monitor.SyncDevices(new[] { "10.0.0.1" });
                events.Clear();

                monitor.ReportAlcoHealth("10.0.0.2", false, 3);

                Assert.Empty(events);
                Assert.False(monitor.GetSnapshot().TryGetAlcoOnline("10.0.0.2", out _));
            }
        }

        [Fact]
        public void SyncDevices_RemovesStaleHealthState()
        {
            using (var monitor = new DeviceHealthMonitor(new FakeInnerageClient()))
            {
                monitor.SyncDevices(new[] { "10.0.0.1" });
                monitor.ReportAlcoHealth("10.0.0.1", false, 3);
                Assert.True(monitor.GetSnapshot().TryGetAlcoOnline("10.0.0.1", out bool online));
                Assert.False(online);

                monitor.SyncDevices(new[] { "10.0.0.2" });

                ConnectionHealthSnapshot snapshot = monitor.GetSnapshot();
                Assert.False(snapshot.TryGetAlcoOnline("10.0.0.1", out _));
                Assert.Equal(new[] { "10.0.0.2" }, snapshot.DeviceAddresses);
            }
        }

        [Fact]
        public void InnerageHealth_UsesThreeFailureThresholdAndNotifies()
        {
            var events = new List<ConnectionHealthChangedEventArgs>();
            using (var monitor = new DeviceHealthMonitor(new FakeInnerageClient()))
            {
                monitor.HealthChanged += (sender, args) => events.Add(args);

                monitor.UpdateInnerageHealth(false, "one");
                monitor.UpdateInnerageHealth(false, "two");

                Assert.Null(monitor.GetSnapshot().InnerageOnline);
                Assert.All(events, e => Assert.Null(e.NotificationMessage));

                monitor.UpdateInnerageHealth(false, "three");

                ConnectionHealthSnapshot offline = monitor.GetSnapshot();
                Assert.True(offline.InnerageOnline.HasValue);
                Assert.False(offline.InnerageOnline.Value);
                Assert.Equal("three", offline.InnerageError);
                Assert.Equal("Нет связи с Innerage. Проверьте сеть и настройки.",
                    events[events.Count - 1].NotificationMessage);
                Assert.True(events[events.Count - 1].NotificationIsError);

                monitor.UpdateInnerageHealth(true, null);

                ConnectionHealthSnapshot online = monitor.GetSnapshot();
                Assert.True(online.InnerageOnline.HasValue);
                Assert.True(online.InnerageOnline.Value);
                Assert.Equal("Связь с Innerage восстановлена.",
                    events[events.Count - 1].NotificationMessage);
                Assert.False(events[events.Count - 1].NotificationIsError);
            }
        }

        [Fact]
        public void InnerageRecovered_RaisedOnlyOnOfflineToOnlineTransition()
        {
            int recovered = 0;
            using (var monitor = new DeviceHealthMonitor(new FakeInnerageClient()))
            {
                monitor.InnerageRecovered += (sender, args) => recovered++;

                monitor.UpdateInnerageHealth(true, null);
                Assert.Equal(0, recovered);

                monitor.UpdateInnerageHealth(false, "one");
                monitor.UpdateInnerageHealth(false, "two");
                monitor.UpdateInnerageHealth(false, "three");
                Assert.Equal(0, recovered);

                monitor.UpdateInnerageHealth(true, null);
                Assert.Equal(1, recovered);

                monitor.UpdateInnerageHealth(true, null);
                Assert.Equal(1, recovered);
            }
        }

        [Fact]
        public async Task CheckInnerage_BecomesOfflineAfterThreeFailuresAndRecovers()
        {
            var client = new FakeInnerageClient
            {
                CheckAvailabilityHandler = token => Task.FromResult("network down")
            };
            using (var monitor = new DeviceHealthMonitor(client))
            {
                await monitor.CheckInnerageAsync(CancellationToken.None);
                await monitor.CheckInnerageAsync(CancellationToken.None);
                await monitor.CheckInnerageAsync(CancellationToken.None);

                Assert.False(monitor.GetSnapshot().InnerageOnline.Value);

                client.CheckAvailabilityHandler = token => Task.FromResult<string>(null);
                await monitor.CheckInnerageAsync(CancellationToken.None);

                Assert.True(monitor.GetSnapshot().InnerageOnline.Value);
            }
        }
    }
}
