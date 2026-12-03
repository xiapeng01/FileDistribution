namespace FileDistribution.Common;

/// <summary>
/// 后台线程更新 UI 绑定时使用的帮助方法。
/// GUI 宿主在启动时注入封送器；控制台等无界面宿主不注入时，回调直接在调用线程执行。
/// </summary>
public static class UiDispatcher
{
    private static Action<Action>? _post;

    /// <summary>由 GUI 宿主注入 UI 线程封送器，控制台程序无需设置。</summary>
    public static Action<Action>? PostAction
    {
        get => _post;
        set => _post = value;
    }

    public static void Post(Action action)
    {
        var post = _post;
        if (post is null)
        {
            action();
            return;
        }

        try
        {
            post(action);
        }
        catch
        {
            // 应用正在退出时忽略。
        }
    }
}
