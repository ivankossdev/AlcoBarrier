using System;
using System.Threading;
using System.Windows.Forms;

namespace AlcoBarrier
{
    internal static class Program
    {
        [STAThread]
        static void Main()
        {
            // ДОБАВЛЕНО (P1): один экземпляр приложения. Два процесса одновременно
            // конкурировали бы за events и состояние карт в Innerage.
            bool createdNew;
            using (var mutex = new Mutex(true, @"Local\AlcoBarrier_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("AlcoBarrier уже запущен.", "AlcoBarrier",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                Run();
            }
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
