using System;
using Microsoft.Win32;

namespace AlcoBarrier
{
    /// <summary>
    /// Автозапуск приложения при входе пользователя.
    /// ДОБАВЛЕНО (P1): запись в HKCU\...\Run, без прав администратора.
    /// Управляется настройкой Autostart в settings.db и галочкой в диалоге настроек.
    /// </summary>
    internal static class Autostart
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "AlcoBarrier";

        public static bool IsEnabled()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
            {
                return key != null && key.GetValue(ValueName) != null;
            }
        }

        public static void Enable(string executablePath)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
            {
                if (key == null) return;
                key.SetValue(ValueName, "\"" + executablePath + "\"");
            }
        }

        public static void Disable()
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
            {
                if (key == null) return;
                key.DeleteValue(ValueName, false);
            }
        }

        /// <summary>Приводит автозапуск в соответствие с настройкой.</summary>
        public static void Apply(bool enabled)
        {
            try
            {
                if (enabled)
                    Enable(System.Windows.Forms.Application.ExecutablePath);
                else
                    Disable();
            }
            catch (Exception ex)
            {
                Logger.Error("Autostart: не удалось изменить автозапуск", ex);
            }
        }
    }
}
