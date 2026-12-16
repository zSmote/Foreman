using Foreman.Core;

namespace Foreman;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // One Foreman at a time: a second double-click brings the open one to the front instead of starting another.
        using var single = new Mutex(true, @"Local\" + AppChannel.Name.Replace(' ', '-') + "-" + Environment.UserName, out var first);
        if (!first)
        {
            // Right after an update the old copy is still closing, so wait for it; otherwise just switch to it.
            var waitMs = args.Contains("--after-update") ? 15_000 : 0;
            bool got;
            try { got = single.WaitOne(waitMs); }
            catch (AbandonedMutexException) { got = true; } // the other copy closed without tidying up
            if (!got) { BringOtherToFront(); return; }
        }

        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) => ShowError(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ShowError(e.ExceptionObject as Exception);
        _ = Task.Run(Updater.CleanUpAfterUpdate);

        var splash = new SplashForm(AppVersion.Display);
        splash.Show();
        splash.Update();
        Application.Run(new BootContext(new MainForm(splash), splash));
    }

    private static void BringOtherToFront()
    {
        try
        {
            var me = System.Diagnostics.Process.GetCurrentProcess();
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(me.ProcessName))
            {
                if (p.Id == me.Id || p.MainWindowHandle == IntPtr.Zero) continue;
                Native.ShowWindow(p.MainWindowHandle, 9); // SW_RESTORE
                Native.SetForegroundWindow(p.MainWindowHandle);
                break;
            }
        }
        catch { }
    }

    private static void ShowError(Exception? ex)
    {
        Log.Error("Unexpected error", ex);
        MessageBox.Show(ex?.Message ?? "Unknown error", AppChannel.Name, MessageBoxButtons.OK, MessageBoxIcon.Error);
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
            _main.Reveal(); // it has been drawing out of sight, so it appears fully drawn
            await Task.Delay(120);
            CloseSplash();
            _main.Activate();
        }

        private void CloseSplash()
        {
            if (!_splash.IsDisposed) { _splash.Close(); _splash.Dispose(); }
        }
    }
}

internal static class Native
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr value);
}
