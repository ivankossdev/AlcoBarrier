using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace AlcoBarrier
{
    /// <summary>
    /// Аудит изменений карт: перед блокировкой/разблокировкой сохраняет полный XML
    /// пользователя из Integriti. Снимки хранятся ограниченное время и позволяют
    /// разобрать инцидент/восстановить карту вручную.
    /// </summary>
    public static class AuditStore
    {
        /// <summary>Срок хранения снимков, дни.</summary>
        public const int RetentionDays = 30;

        private static bool _securityApplied;

        /// <summary>Каталог снимков по умолчанию.</summary>
        public static string DefaultDirectory
        {
            get { return DataDirectory.BackupsPath; }
        }

        /// <summary>
        /// Сохраняет XML до изменения. Ошибка аудита не должна отменять блокировку,
        /// поэтому исключения только логируются.
        /// </summary>
        public static string SaveUserSnapshot(string userAddress, string action, string xml,
            DateTime? timestamp = null, string directory = null)
        {
            if (string.IsNullOrWhiteSpace(userAddress) || string.IsNullOrWhiteSpace(xml))
                return null;

            try
            {
                string dir = directory ?? DefaultDirectory;
                EnsureDirectory(dir);

                string safeAddress = Sanitize(userAddress);
                string safeAction = Sanitize(action ?? "change");
                DateTime time = timestamp ?? DateTime.Now;
                string fileName = $"{safeAddress}-{time:yyyyMMdd-HHmmss-fff}-{safeAction}.xml";
                string path = Path.Combine(dir, fileName);

                File.WriteAllText(path, xml, new UTF8Encoding(false));
                Logger.Info($"Аудит Integriti: сохранён снимок {fileName}");
                return path;
            }
            catch (Exception ex)
            {
                Logger.Error($"Аудит Integriti: не удалось сохранить снимок {userAddress}", ex);
                return null;
            }
        }

        /// <summary>Удаляет снимки старше RetentionDays. Возвращает число удалённых.</summary>
        public static int Cleanup(int retentionDays = RetentionDays, string directory = null)
        {
            if (retentionDays <= 0)
                return 0;

            string dir = directory ?? DefaultDirectory;
            if (!Directory.Exists(dir))
                return 0;

            int deleted = 0;
            DateTime cutoff = DateTime.UtcNow.AddDays(-retentionDays);

            foreach (string file in Directory.GetFiles(dir, "*.xml"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                    {
                        File.Delete(file);
                        deleted++;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Аудит Integriti: не удалось удалить {Path.GetFileName(file)}: {ex.Message}");
                }
            }

            if (deleted > 0)
                Logger.Info($"Аудит Integriti: удалено снимков старше {retentionDays} дн.: {deleted}");

            return deleted;
        }

        private static void EnsureDirectory(string directory)
        {
            Directory.CreateDirectory(directory);

            if (_securityApplied || !IsAdministrator())
                return;

            try
            {
                var info = new DirectoryInfo(directory);
                DirectorySecurity security = info.GetAccessControl();
                security.SetAccessRuleProtection(true, false);

                var admin = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                const InheritanceFlags inherit =
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

                security.AddAccessRule(new FileSystemAccessRule(
                    admin, FileSystemRights.FullControl, inherit, PropagationFlags.None,
                    AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(
                    system, FileSystemRights.FullControl, inherit, PropagationFlags.None,
                    AccessControlType.Allow));

                info.SetAccessControl(security);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Аудит Integriti: не удалось ограничить доступ к {directory}: {ex.Message}");
            }
            finally
            {
                _securityApplied = true;
            }
        }

        private static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    return new WindowsPrincipal(identity)
                        .IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        private static string Sanitize(string value)
        {
            var builder = new StringBuilder(value.Length);
            char[] invalid = Path.GetInvalidFileNameChars();

            foreach (char c in value)
            {
                builder.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            }

            string result = builder.ToString().Trim();
            return result.Length == 0 ? "unknown" : result;
        }
    }
}
