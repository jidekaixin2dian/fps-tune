namespace FpsTune.Wpf.Services;

/// <summary>UI 订阅方失败不能中断状态机、清理步骤，或影响其余订阅方。</summary>
internal static class SessionNotifications
{
    internal static void Publish(Action? observers, string area)
    {
        foreach (var observer in Delegate.EnumerateInvocationList(observers))
        {
            try { observer(); }
            catch (Exception ex) { ErrorLog.Write(area, ex); }
        }
    }
}
