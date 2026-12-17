namespace DualAudio;

internal static class Program
{
    private const string MutexName = @"Local\DualAudio.SingleInstance";
    private const string ShowEventName = @"Local\DualAudio.Show";

    [STAThread]
    private static void Main(string[] args)
    {
        using var mutex = new Mutex(true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            // Already running (maybe hidden in the tray): ask it to show its window.
            try
            {
                using var existing = EventWaitHandle.OpenExisting(ShowEventName);
                existing.Set();
            }
            catch
            {
                // The other instance is still starting up.
            }
            return;
        }

        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            Log.Write("Unexpected error", e.Exception);
            MessageBox.Show($"Something went wrong:\n\n{e.Exception.Message}\n\nDetails were written to {Log.FilePath}",
                "DualAudio", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Write("Fatal error", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()));

        bool startHidden = args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));
        bool devTools = args.Any(a => string.Equals(a, "--devtools", StringComparison.OrdinalIgnoreCase));
        Log.Write($"DualAudio starting (Windows {Environment.OSVersion.Version}, {(Environment.Is64BitProcess ? "x64" : "x86")})");
        Application.Run(new AppController(startHidden, showSignal, devTools));
        GC.KeepAlive(mutex);
    }
}
