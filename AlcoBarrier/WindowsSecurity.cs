using System.Security.Principal;

namespace AlcoBarrier
{
    /// <summary>
    /// Проверка прав текущего процесса. Приложение должно запускаться с правами
    /// администратора: это требуется для доступа к каталогу данных, защищённому ACL.
    /// </summary>
    internal static class WindowsSecurity
    {
        public static bool IsAdministrator()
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
    }
}
