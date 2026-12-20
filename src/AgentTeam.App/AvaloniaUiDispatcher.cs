using AgentTeam.Presentation;
using Avalonia.Threading;

namespace AgentTeam.App;

/// <summary>桌面端 UI 调度：把表现层的界面更新落到 Avalonia 的 UI 线程。</summary>
internal sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public bool IsOnUiThread => Dispatcher.UIThread.CheckAccess();

    public void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        Dispatcher.UIThread.Post(action);
    }
}
