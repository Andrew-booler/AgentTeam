using Avalonia;

namespace AgentTeam.App;

internal static class Program
{
    /// <summary>桌面单实例互斥：避免两个进程同时读写同一份 SQLite；与启动恢复的竞态抢占互为补充。</summary>
    private const string SingleInstanceMutexName = "AgentTeam.Desktop.SingleInstance";

    [STAThread]
    public static void Main(string[] args)
    {
        using var mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out var createdNew);
        if (!createdNew)
        {
            return;
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
