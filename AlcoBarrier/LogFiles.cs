using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace AlcoBarrier
{
    /// <summary>
    /// Чтение и сохранение дневных логов программы. Файлы открываются с
    /// FileShare.ReadWrite | FileShare.Delete, чтобы можно было смотреть лог
    /// в момент, когда приложение в него дописывает строки.
    /// </summary>
    internal static class LogFiles
    {
        /// <summary>Список логов alco-*.log, новые файлы идут первыми.</summary>
        public static List<string> GetLogFiles(string directory)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return result;

            foreach (string file in Directory.GetFiles(directory, "alco-*.log"))
                result.Add(file);

            result.Sort((left, right) => string.Compare(
                Path.GetFileName(right), Path.GetFileName(left),
                StringComparison.OrdinalIgnoreCase));
            return result;
        }

        public static string ReadLog(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, new UTF8Encoding(false), true))
            {
                return reader.ReadToEnd();
            }
        }

        /// <summary>Сохраняет копию выбранного лога. Исходный файл перезаписать нельзя.</summary>
        public static void SaveLog(string sourcePath, string targetPath)
        {
            if (PathsEqual(sourcePath, targetPath))
                throw new InvalidOperationException("Нельзя сохранить лог поверх исходного файла.");

            using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            using (var target = new FileStream(targetPath, FileMode.Create, FileAccess.Write,
                       FileShare.None))
            {
                source.CopyTo(target);
            }
        }

        /// <summary>Сохраняет все alco-*.log в ZIP-архив. Возвращает число файлов.</summary>
        public static int SaveAllAsZip(string directory, string targetPath)
        {
            List<string> files = GetLogFiles(directory);
            if (files.Count == 0)
                throw new InvalidOperationException("Логов для сохранения нет.");

            using (var zipStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write,
                       FileShare.None))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                foreach (string file in files)
                {
                    using (var source = new FileStream(file, FileMode.Open, FileAccess.Read,
                               FileShare.ReadWrite | FileShare.Delete))
                    {
                        ZipArchiveEntry entry = archive.CreateEntry(Path.GetFileName(file),
                            CompressionLevel.Optimal);
                        using (Stream entryStream = entry.Open())
                            source.CopyTo(entryStream);
                    }
                }
            }

            return files.Count;
        }

        private static bool PathsEqual(string left, string right)
        {
            try
            {
                return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }
}
