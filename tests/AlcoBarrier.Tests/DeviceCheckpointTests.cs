using System;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class DeviceCheckpointTests
    {
        [Fact]
        public void InitialValue_IsTrimmed_AndSameValueIsNotPersisted()
        {
            int persistCalls = 0;
            var checkpoint = new DeviceCheckpoint("10.0.0.1", " 10 ", (ip, value) =>
            {
                persistCalls++;
            });

            Assert.Equal("10", checkpoint.Value);
            Assert.False(checkpoint.SaveIfChanged("10"));
            Assert.Equal(0, persistCalls);
        }

        [Fact]
        public void SaveIfChanged_PersistsOnlyChangedValue()
        {
            int persistCalls = 0;
            string persistedIp = null;
            string persistedValue = null;
            var checkpoint = new DeviceCheckpoint("10.0.0.1", "10", (ip, value) =>
            {
                persistCalls++;
                persistedIp = ip;
                persistedValue = value;
            });

            Assert.True(checkpoint.SaveIfChanged("11"));
            Assert.Equal(1, persistCalls);
            Assert.Equal("10.0.0.1", persistedIp);
            Assert.Equal("11", persistedValue);
            Assert.Equal("11", checkpoint.Value);

            Assert.False(checkpoint.SaveIfChanged("11"));
            Assert.Equal(1, persistCalls);

            Assert.True(checkpoint.SaveIfChanged("12"));
            Assert.Equal(2, persistCalls);
            Assert.Equal("12", checkpoint.Value);
        }

        [Fact]
        public void SaveIfChanged_DoesNotAdvanceMemoryWhenPersistFails()
        {
            var checkpoint = new DeviceCheckpoint("10.0.0.1", "10", (ip, value) =>
            {
                throw new InvalidOperationException("db is unavailable");
            });

            Assert.Throws<InvalidOperationException>(() => checkpoint.SaveIfChanged("11"));
            Assert.Equal("10", checkpoint.Value);
        }
    }
}
