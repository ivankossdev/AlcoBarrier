using System;
using System.Globalization;
using AlcoBarrier;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class AlcoClockSyncTests
    {
        [Fact]
        public void BuildSetTimeCommand_UsesExactTimeFields()
        {
            var time = new DateTime(2026, 12, 16, 9, 5, 7);

            string command = AlcoClockSync.BuildSetTimeCommand(time);

            Assert.Equal(
                "{\"cmdType\":\"setTime\",\"Date\":\"2026-12-16\",\"Hours\":9,\"Minutes\":5,\"Seconds\":7}",
                command);
        }

        [Fact]
        public void TryParseDeviceTime_ReadsSeparateDateAndTimeFields()
        {
            string json = "{\"Year\":\"2026\",\"Month\":\"12\",\"Day\":\"16\"," +
                          "\"Hours\":\"9\",\"Minutes\":\"5\",\"Seconds\":\"7\"}";

            bool parsed = AlcoClockSync.TryParseDeviceTime(json, out DateTime time, out string error);

            Assert.True(parsed);
            Assert.Null(error);
            Assert.Equal(new DateTime(2026, 12, 16, 9, 5, 7), time);
        }

        [Fact]
        public void TryParseDeviceTime_ReadsDateAndTimeStrings()
        {
            string json = "{\"Date\":\"2026-12-16\",\"Time\":\"09-05-07\"}";

            bool parsed = AlcoClockSync.TryParseDeviceTime(json, out DateTime time, out string error);

            Assert.True(parsed);
            Assert.Null(error);
            Assert.Equal(new DateTime(2026, 12, 16, 9, 5, 7), time);
        }

        [Fact]
        public void IsDriftSignificant_UsesStrictlyGreaterThanSixtySeconds()
        {
            var pcTime = new DateTime(2026, 12, 16, 12, 0, 0);

            Assert.False(AlcoClockSync.IsDriftSignificant(
                pcTime.AddSeconds(AlcoClockSync.DriftThresholdSeconds), pcTime, out TimeSpan atThreshold));
            Assert.Equal(TimeSpan.FromSeconds(60), atThreshold);

            Assert.True(AlcoClockSync.IsDriftSignificant(
                pcTime.AddSeconds(-61), pcTime, out TimeSpan overThreshold));
            Assert.Equal(TimeSpan.FromSeconds(-61), overThreshold);
        }

        [Fact]
        public void IsDeviceIdle_RequiresAnalyzerStatusCodeFour()
        {
            Assert.True(AlcoClockSync.IsDeviceIdle("{\"AnalyzerStat\":{\"Code\":4}}"));
            Assert.False(AlcoClockSync.IsDeviceIdle("{\"AnalyzerStat\":{\"Code\":3}}"));
            Assert.False(AlcoClockSync.IsDeviceIdle("not json"));
        }

        [Fact]
        public void IsSetTimeSuccess_RequiresOkResultCaseInsensitively()
        {
            Assert.True(AlcoClockSync.IsSetTimeSuccess("{\"Result\":\"Ok\"}"));
            Assert.True(AlcoClockSync.IsSetTimeSuccess("{\"Result\":\"OK\"}"));
            Assert.False(AlcoClockSync.IsSetTimeSuccess("{\"Result\":\"Error\"}"));
        }

        [Fact]
        public void FormatDrift_IncludesSignMinutesAndSeconds()
        {
            TimeSpan drift = TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(3);

            Assert.Equal("+2 мин 3 с", AlcoClockSync.FormatDrift(drift));
            Assert.Equal("-2 мин 3 с", AlcoClockSync.FormatDrift(drift.Negate()));
        }
    }
}
