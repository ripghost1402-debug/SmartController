using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Windows;

namespace SmartController
{
    public partial class App : Application
    {
        private const string MutexName = "SmartController.AI.SingleInstance";
        private const string ShowEventName = "SmartController.AI.ShowWindow";

        private static Mutex mutex = null!;
        private static EventWaitHandle showEvent = null!;

        public static bool IsAdministrator()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity)
                    .IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Reabre o programa pedindo permissão de administrador.
        // Retorna false se o usuário recusar o aviso do Windows.
        public static bool RestartAsAdministrator()
        {
            try
            {
                var info = new ProcessStartInfo
                {
                    FileName = Environment.ProcessPath ?? "",
                    Arguments = "--restarted",
                    UseShellExecute = true,
                    Verb = "runas"
                };

                Process.Start(info);
                return true;
            }
            catch (Win32Exception)
            {
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            // O programa só fecha quando você escolhe Sair.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // Rede de segurança: abriu sem administrador, reabre elevado.
            if (!IsAdministrator() && RestartAsAdministrator())
            {
                Shutdown();
                return;
            }

            // Uma única cópia: se já existe uma rodando, só mostra a janela dela.
            bool restarted = e.Args.Contains("--restarted");
            bool createdNew = false;

            for (int i = 0; i < 17; i++)
            {
                mutex = new Mutex(true, MutexName, out createdNew);

                if (createdNew || !restarted)
                    break;

                mutex.Dispose();
                Thread.Sleep(500);
            }

            if (!createdNew)
            {
                try
                {
                    EventWaitHandle.OpenExisting(ShowEventName).Set();
                }
                catch (Exception)
                {
                    // a outra cópia ainda está abrindo
                }

                Shutdown();
                return;
            }

            showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

            var waiter = new Thread(() =>
            {
                while (showEvent.WaitOne())
                    Dispatcher.BeginInvoke(new Action(ShowMainWindow));
            })
            {
                IsBackground = true
            };
            waiter.Start();

            base.OnStartup(e);

            var window = new MainWindow();
            MainWindow = window;

            // Iniciado com o Windows: fica só na bandeja, sem abrir a janela.
            if (e.Args.Contains("--background"))
                window.BackgroundStart();
            else
                window.Show();
        }

        private static void ShowMainWindow()
        {
            (Current.MainWindow as MainWindow)?.ShowFromTray();
        }
    }
}
