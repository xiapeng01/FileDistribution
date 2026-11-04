using System.Windows;
using System.Windows.Threading;

namespace FileDistribution.Common;

/// <summary>后台线程更新 UI 绑定时使用的帮助方法。</summary>
public static class UiDispatcher
{
    public static void Post(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            action();
            return;
        }

        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        try
        {
            dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
        }
        catch
        {
            // 应用正在退出时忽略。
        }
    }
}
