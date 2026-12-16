using Foreman.Core;

namespace Foreman;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) => ShowError(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ShowError(e.ExceptionObject as Exception);
        _ = Task.Run(Updater.CleanUpAfterUpdate);

        var splash = new SplashForm(AppVersion.Display);
        splash.Show();
        splash.Update();
        Application.Run(new BootContext(new MainForm(splash), splash));
    }

    private static void ShowError(Exception? ex)
    {
        Log.Error("Unexpected error", ex);
        MessageBox.Show(ex?.Message ?? "Unknown error", "Foreman", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    /// <summary>Shows the boot screen until the main window has its first screen ready, then swaps them.</summary>
    private sealed class BootContext : ApplicationContext
    {
        private readonly MainForm _main;
        private readonly SplashForm _splash;
        private readonly System.Windows.Forms.Timer _fallback = new() { Interval = 30_000 };
        private bool _shown;

        public BootContext(MainForm main, SplashForm splash)
        {
            _main = main;
            _splash = splash;
            MainForm = main;
            main.Ready += ShowMain;
            main.FormClosed += (_, _) => CloseSplash();
            _fallback.Tick += (_, _) => ShowMain(); // never leave someone staring at the boot screen
            _fallback.Start();
            main.Begin();
        }

        private async void ShowMain()
        {
            if (_shown || _main.IsDisposed) return;
            _shown = true;
            _fallback.Stop();
            _splash.TopMost = true; // keep the boot screen in front while the window draws underneath
            _main.Show();
            _main.Activate();
            await Task.Delay(350);
            CloseSplash();
            _main.Activate();
        }

        private void CloseSplash()
        {
            if (!_splash.IsDisposed) { _splash.Close(); _splash.Dispose(); }
        }
    }
}
