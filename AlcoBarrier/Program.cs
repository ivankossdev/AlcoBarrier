using System;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

namespace AlcoBarrier
{
    internal static class Program
    {
        // ИЗМЕНЕНО (P2): один экземпляр на все сеансы Windows. Local\ действует
        // только в пределах сеанса, поэтому два пользователя в RDP могли запустить
        // два экземпляра на одних и тех же базах и Innerage.
        private const string SingleInstanceMutexName = @"Global\AlcoBarrier_SingleInstance";

        [STAThread]
        static void Main()
        {
            // Приложению нужны права администратора: каталог данных закрыт ACL,
            // а диалог настроек недоступен обычным пользователям.
            if (!WindowsSecurity.IsAdministrator())
            {
                MessageBox.Show(
                    "AlcoBarrier требует прав администратора. Запустите программу " +
                    "от имени администратора.",
                    "AlcoBarrier", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            Mutex mutex = null;
            bool createdNew;
            try
            {
                mutex = CreateSingleInstanceMutex(out createdNew);
            }
            catch (UnauthorizedAccessException)
            {
                // Мьютекс существует, но его ACL не позволяет открыть объект.
                // Это всё равно означает, что экземпляр уже запущен (например,
                // другим пользователем), поэтому второй запускать нельзя.
                createdNew = false;
            }

            if (!createdNew)
            {
                // Не держим свой handle, пока показано сообщение: иначе объект
                // переживёт завершение первого экземпляра и заблокирует следующий запуск.
                mutex?.Dispose();
                MessageBox.Show("AlcoBarrier уже запущен.", "AlcoBarrier",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using (mutex)
            {
                Run();
            }
        }

        /// <summary>
        /// Создаёт глобальный мьютекс с доступом для всех аутентифицированных
        /// пользователей. Без явного ACL второй пользователь в другом сеансе
        /// получит UnauthorizedAccessException вместо createdNew = false.
        /// </summary>
        private static Mutex CreateSingleInstanceMutex(out bool createdNew)
        {
            var security = new MutexSecurity();
            security.AddAccessRule(new MutexAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                MutexRights.Modify | MutexRights.Synchronize,
                AccessControlType.Allow));

            return new Mutex(true, SingleInstanceMutexName, out createdNew, security);
        }

        private static void Run()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) =>
            {
                // ИЗМЕНЕНО (этап C2): Console.WriteLine -> Logger.Error.
                Logger.Error("UI thread exception", e.Exception);
                MessageBox.Show(e.Exception.ToString(), "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };

            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                Logger.Error("Unhandled exception", e.ExceptionObject as Exception);
            };

            try
            {
                using (var host = new AppHost())
                {
                    var form = new MainForm(host);
                    host.Start();
                    Application.Run(form);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Fatal startup error", ex);
                MessageBox.Show(ex.ToString(), "Ошибка запуска", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
