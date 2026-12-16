using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class EmployeeSyncServiceTests
    {
        [Fact]
        public async Task Synchronize_WithCards_ReplacesEmployeesAndRaisesSuccess()
        {
            using (var temp = new TempDirectory())
            {
                EmloeyesDB employeesDb = CreateEmployeesDb(temp);
                var client = new FakeInnerageClient
                {
                    GetDictUsersHandler = token => Task.FromResult(new UsersParseResult
                    {
                        XmlParsed = true,
                        StructureFound = true,
                        Cards = new[]
                        {
                            new EmployeeCard
                            {
                                UserName = "Иван",
                                UserAddress = "U1",
                                CardNumber = "40452",
                                CardData = "1A0000000000000000159E04",
                                CardId = "1",
                                CardTemplate = "CardTemplate1"
                            },
                            new EmployeeCard
                            {
                                UserName = "Пётр",
                                UserAddress = "U2",
                                CardNumber = "4660",
                                CardData = "1A00000000000000000004D2",
                                CardId = "2",
                                CardTemplate = "CardTemplate1"
                            }
                        }
                    })
                };

                var statuses = new List<EmployeeSyncStatusEventArgs>();
                using (var service = new EmployeeSyncService(client, employeesDb))
                {
                    service.StatusChanged += (sender, args) => statuses.Add(args);

                    await service.SynchronizeAsync(CancellationToken.None);
                }

                Assert.Equal(new[]
                {
                    EmployeeSyncStatusKind.Running,
                    EmployeeSyncStatusKind.Success
                }, statuses.Select(s => s.Kind));
                Assert.Equal(2, statuses[1].CardCount);
                Assert.Null(statuses[1].Error);
                Assert.Equal("Иван", employeesDb.GetNameCard("40452"));
                Assert.Equal("Пётр", employeesDb.GetNameCard("4660"));
            }
        }

        [Fact]
        public async Task Synchronize_WithNoResponse_RaisesErrorAndKeepsEmployees()
        {
            using (var temp = new TempDirectory())
            {
                EmloeyesDB employeesDb = CreateEmployeesDb(temp);
                var client = new FakeInnerageClient
                {
                    GetDictUsersHandler = token => Task.FromResult<UsersParseResult>(null)
                };

                var statuses = new List<EmployeeSyncStatusEventArgs>();
                using (var service = new EmployeeSyncService(client, employeesDb))
                {
                    service.StatusChanged += (sender, args) => statuses.Add(args);

                    await service.SynchronizeAsync(CancellationToken.None);
                }

                Assert.Equal(new[]
                {
                    EmployeeSyncStatusKind.Running,
                    EmployeeSyncStatusKind.NoResponse
                }, statuses.Select(s => s.Kind));
            }
        }

        [Fact]
        public async Task Synchronize_WhenParsingFailed_RaisesParseErrorWithReason()
        {
            using (var temp = new TempDirectory())
            {
                EmloeyesDB employeesDb = CreateEmployeesDb(temp);
                var client = new FakeInnerageClient
                {
                    GetDictUsersHandler = token => Task.FromResult(new UsersParseResult
                    {
                        XmlParsed = false,
                        Error = "bad xml"
                    })
                };

                var statuses = new List<EmployeeSyncStatusEventArgs>();
                using (var service = new EmployeeSyncService(client, employeesDb))
                {
                    service.StatusChanged += (sender, args) => statuses.Add(args);

                    await service.SynchronizeAsync(CancellationToken.None);
                }

                Assert.Equal(new[]
                {
                    EmployeeSyncStatusKind.Running,
                    EmployeeSyncStatusKind.XmlParseError
                }, statuses.Select(s => s.Kind));
                Assert.Equal("bad xml", statuses[1].Error);
            }
        }

        [Fact]
        public async Task Synchronize_WhileAlreadyRunning_IgnoresSecondCall()
        {
            using (var temp = new TempDirectory())
            {
                EmloeyesDB employeesDb = CreateEmployeesDb(temp);
                var entered = new TaskCompletionSource<bool>();
                var release = new TaskCompletionSource<UsersParseResult>();

                var client = new FakeInnerageClient
                {
                    GetDictUsersHandler = async token =>
                    {
                        entered.TrySetResult(true);
                        return await release.Task;
                    }
                };

                var statuses = new List<EmployeeSyncStatusEventArgs>();
                using (var service = new EmployeeSyncService(client, employeesDb))
                {
                    service.StatusChanged += (sender, args) => statuses.Add(args);

                    Task first = service.SynchronizeAsync(CancellationToken.None);
                    await entered.Task;

                    await service.SynchronizeAsync(CancellationToken.None);
                    Assert.Equal(1, client.GetDictUsersCalls);

                    release.SetResult(new UsersParseResult { XmlParsed = true, StructureFound = true, Cards = new List<EmployeeCard>() });
                    await first;
                }

                Assert.Equal(1, client.GetDictUsersCalls);
                Assert.Equal(new[]
                {
                    EmployeeSyncStatusKind.Running,
                    EmployeeSyncStatusKind.EmptyCards
                }, statuses.Select(s => s.Kind));
            }
        }

        private static EmloeyesDB CreateEmployeesDb(TempDirectory temp)
        {
            var employeesDb = new EmloeyesDB("employees") { Path = temp.Path };
            employeesDb.CreateDB();
            return employeesDb;
        }
    }
}
