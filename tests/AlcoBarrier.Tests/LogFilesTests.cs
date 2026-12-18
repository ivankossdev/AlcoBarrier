using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class LogFilesTests
    {
        [Fact]
        public void GetLogFiles_ReturnsOnlyAlcoLogsNewestFirst()
        {
            using (var temp = new TempDirectory())
            {
                File.WriteAllText(temp.Combine("alco-2026-12-17.log"), "old");
                File.WriteAllText(temp.Combine("alco-2026-12-18.log"), "new");
                File.WriteAllText(temp.Combine("other.log"), "skip");

                List<string> files = LogFiles.GetLogFiles(temp.Path);

                Assert.Equal(2, files.Count);
                Assert.Equal("alco-2026-12-18.log", Path.GetFileName(files[0]));
                Assert.Equal("alco-2026-12-17.log", Path.GetFileName(files[1]));
            }
        }

        [Fact]
        public void ReadLog_ReadsWhileFileIsOpenForWriting()
        {
            using (var temp = new TempDirectory())
            {
                string source = temp.Combine("alco-2026-12-18.log");
                File.WriteAllText(source, "строка 1\nстрока 2", new UTF8Encoding(false));

                using (new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    string content = LogFiles.ReadLog(source);
                    Assert.Equal("строка 1\nстрока 2", content);
                }
            }
        }

        [Fact]
        public void SaveLog_CopiesContent()
        {
            using (var temp = new TempDirectory())
            {
                string source = temp.Combine("alco-2026-12-18.log");
                string target = temp.Combine("copy.log");
                File.WriteAllText(source, "строка 1\nстрока 2", new UTF8Encoding(false));

                using (new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    LogFiles.SaveLog(source, target);
                }

                Assert.Equal("строка 1\nстрока 2", File.ReadAllText(target, Encoding.UTF8));
            }
        }

        [Fact]
        public void SaveLog_RejectsSourceAsTarget()
        {
            using (var temp = new TempDirectory())
            {
                string source = temp.Combine("alco-2026-12-18.log");
                File.WriteAllText(source, "x");

                Assert.Throws<InvalidOperationException>(() => LogFiles.SaveLog(source, source));
            }
        }

        [Fact]
        public void SaveAllAsZip_IncludesAllLogs()
        {
            using (var temp = new TempDirectory())
            {
                File.WriteAllText(temp.Combine("alco-2026-12-17.log"), "one");
                File.WriteAllText(temp.Combine("alco-2026-12-18.log"), "two");
                File.WriteAllText(temp.Combine("other.log"), "skip");

                string zipPath = temp.Combine("logs.zip");
                int saved = LogFiles.SaveAllAsZip(temp.Path, zipPath);

                Assert.Equal(2, saved);

                var entries = new Dictionary<string, string>(StringComparer.Ordinal);
                using (var zipStream = File.OpenRead(zipPath))
                using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Read))
                {
                    Assert.Equal(2, archive.Entries.Count);
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
                            entries[entry.FullName] = reader.ReadToEnd();
                    }
                }

                Assert.Equal("one", entries["alco-2026-12-17.log"]);
                Assert.Equal("two", entries["alco-2026-12-18.log"]);
            }
        }

        [Fact]
        public void SaveAllAsZip_WithoutLogsThrows()
        {
            using (var temp = new TempDirectory())
            {
                string zipPath = temp.Combine("logs.zip");
                Assert.Throws<InvalidOperationException>(
                    () => LogFiles.SaveAllAsZip(temp.Path, zipPath));
            }
        }
    }
}
