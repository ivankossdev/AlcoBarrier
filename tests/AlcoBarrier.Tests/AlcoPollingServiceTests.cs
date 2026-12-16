using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AlcoBarrier;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class AlcoPollingServiceTests
    {
        [Fact]
        public async Task PollOnce_InitializesEmptyCheckpointWithoutReadingRecords()
        {
            var calls = new List<string>();
            string checkpoint = null;
            int processed = 0;

            var service = new AlcoPollingService(
                send: (request, token) =>
                {
                    calls.Add(request);
                    return Task.FromResult("{\"LastRecord\":{\"MemAddr\":\"10\"}}");
                },
                getCheckpoint: () => checkpoint,
                saveCheckpoint: value => checkpoint = value,
                processRecord: (record, token) =>
                {
                    processed++;
                    return Task.CompletedTask;
                },
                delay: (ms, token) => Task.CompletedTask);

            bool result = await service.PollOnceAsync(CancellationToken.None);

            Assert.True(result);
            Assert.Equal("10", checkpoint);
            Assert.Equal(0, processed);
            Assert.Single(calls);
        }

        [Fact]
        public async Task PollOnce_ProcessesRecordsAfterCheckpointAndAdvancesCheckpoint()
        {
            var calls = new List<string>();
            var processed = new List<string>();
            string checkpoint = "10";

            var service = new AlcoPollingService(
                send: (request, token) =>
                {
                    calls.Add(request);
                    if (request.Contains("getLogInf"))
                        return Task.FromResult("{\"LastRecord\":{\"MemAddr\":\"12\"}}");

                    if (request.Contains("\"MemAddr\":\"11\""))
                        return Task.FromResult("{\"Records\":[{\"MemAddr\":\"11\"}]}");

                    if (request.Contains("\"MemAddr\":\"12\""))
                        return Task.FromResult("{\"Records\":[{\"MemAddr\":\"12\"}]}");

                    return Task.FromResult<string>(null);
                },
                getCheckpoint: () => checkpoint,
                saveCheckpoint: value => checkpoint = value,
                processRecord: (record, token) =>
                {
                    processed.Add(record);
                    return Task.CompletedTask;
                },
                delay: (ms, token) => Task.CompletedTask);

            bool result = await service.PollOnceAsync(CancellationToken.None);

            Assert.True(result);
            Assert.Equal("12", checkpoint);
            Assert.Equal(new[] { "{\"Records\":[{\"MemAddr\":\"11\"}]}", "{\"Records\":[{\"MemAddr\":\"12\"}]}" }, processed);
        }

        [Fact]
        public async Task PollOnce_DoesNotAdvanceCheckpointWhenRecordProcessingFails()
        {
            string checkpoint = "10";
            int attempts = 0;

            var service = new AlcoPollingService(
                send: (request, token) =>
                {
                    if (request.Contains("getLogInf"))
                        return Task.FromResult("{\"LastRecord\":{\"MemAddr\":\"11\"}}");

                    return Task.FromResult("{\"Records\":[{\"MemAddr\":\"11\"}]}");
                },
                getCheckpoint: () => checkpoint,
                saveCheckpoint: value => checkpoint = value,
                processRecord: (record, token) =>
                {
                    attempts++;
                    throw new InvalidOperationException("processing failed");
                },
                delay: (ms, token) => Task.CompletedTask);

            bool result = await service.PollOnceAsync(CancellationToken.None);

            Assert.True(result);
            Assert.Equal("10", checkpoint);
            Assert.Equal(1, attempts);
            Assert.Equal(1, service.ConsecutiveFailures);
        }

        [Fact]
        public async Task PollOnce_ProcessingFailureReportsUnhealthyAndRecovers()
        {
            string checkpoint = "10";
            bool fail = true;
            bool? connected = null;
            int failures = -1;

            var service = new AlcoPollingService(
                send: (request, token) =>
                {
                    if (request.Contains("getLogInf"))
                        return Task.FromResult("{\"LastRecord\":{\"MemAddr\":\"11\"}}");

                    return Task.FromResult("{\"Records\":[{\"MemAddr\":\"11\"}]}");
                },
                getCheckpoint: () => checkpoint,
                saveCheckpoint: value => checkpoint = value,
                processRecord: (record, token) =>
                {
                    if (fail)
                        throw new InvalidOperationException("processing failed");
                    return Task.CompletedTask;
                },
                delay: (ms, token) => Task.CompletedTask,
                health: (ok, count) =>
                {
                    connected = ok;
                    failures = count;
                });

            await service.PollOnceAsync(CancellationToken.None);
            Assert.False(connected);
            Assert.Equal(1, failures);
            Assert.Equal("10", checkpoint);

            fail = false;
            await service.PollOnceAsync(CancellationToken.None);
            Assert.True(connected);
            Assert.Equal(0, failures);
            Assert.Equal("11", checkpoint);
        }

        [Fact]
        public async Task PollOnce_RetriesGetLogThreeTimesBeforeReportingFailure()
        {
            int getLogAttempts = 0;

            var service = new AlcoPollingService(
                send: (request, token) =>
                {
                    if (request.Contains("getLogInf"))
                        return Task.FromResult("{\"LastRecord\":{\"MemAddr\":\"11\"}}");

                    getLogAttempts++;
                    return Task.FromResult("not json");
                },
                getCheckpoint: () => "10",
                saveCheckpoint: value => { },
                processRecord: (record, token) => Task.CompletedTask,
                delay: (ms, token) => Task.CompletedTask);

            await service.PollOnceAsync(CancellationToken.None);

            Assert.Equal(AlcoPollingService.GetLogRetries, getLogAttempts);
            Assert.Equal(1, service.ConsecutiveFailures);
        }
    }
}
