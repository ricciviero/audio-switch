using System.Runtime.InteropServices;

// Le DLL di sistema si caricano solo da System32, mai da cartelle scrivibili dall'utente.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace CambiaAudio;

static class Program
{
    static TrayApp? app;

    [STAThread]
    static void Main()
    {
        // Una sola copia alla volta: una seconda non potrebbe registrare la scorciatoia.
        using var mutex = new Mutex(true, @"Local\CambiaAudio", out bool firstInstance);
        if (!firstInstance) return;

        // Errori imprevisti, agganciati prima che parta l'interfaccia:
        // quelli dell'interfaccia si registrano e l'app continua; quelli fatali si registrano
        // e l'icona viene tolta, così non resta un'icona fantasma nella barra.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ErrorLog.Write("Errore nell'interfaccia", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            ErrorLog.Write("Errore fatale", e.ExceptionObject as Exception);
            app?.RemoveTrayIcon();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            ErrorLog.Write("Errore in un'attività in background", e.Exception);
            e.SetObserved();
        };

        ApplicationConfiguration.Initialize();
        app = new TrayApp();
        Application.Run(app);
    }
}
