namespace Foreman;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) => ShowError(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ShowError(e.ExceptionObject as Exception);
        Application.Run(new MainForm());
    }

    private static void ShowError(Exception? ex)
    {
        Foreman.Core.Log.Error("Unexpected error", ex);
        MessageBox.Show(ex?.Message ?? "Unknown error", "Foreman", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
