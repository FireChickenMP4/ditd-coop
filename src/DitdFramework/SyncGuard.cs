using System;

namespace DitdFramework;

/// <summary>
/// 远端同步写回保护作用域：嵌套计数保证主线程上写回游戏对象时，
/// Harmony 出口事件可以据此跳过上报，避免形成同步回流死循环。
/// </summary>
public static class SyncGuard
{
    [ThreadStatic]
    private static int _depth;

    public static bool IsApplyingRemote => _depth > 0;

    public static IDisposable ApplyingRemote()
    {
        _depth++;
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_depth > 0) _depth--;
        }
    }
}
