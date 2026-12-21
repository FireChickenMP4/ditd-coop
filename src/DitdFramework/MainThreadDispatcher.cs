using System;
using System.Collections.Generic;
using MelonLoader;

namespace DitdFramework;

/// <summary>将后台线程回调切回 Unity 主线程执行，队列有界由 Pump 每帧限量消费。</summary>
public sealed class MainThreadDispatcher
{
    private readonly object _lock = new();
    private readonly Queue<Action> _queue = new();

    public int PendingCount
    {
        get { lock (_lock) return _queue.Count; }
    }

    public void Enqueue(Action action)
    {
        if (action == null) throw new ArgumentNullException(nameof(action));
        lock (_lock) _queue.Enqueue(action);
    }

    /// <summary>在 Unity 主线程调用；返回本次实际执行的回调数量。</summary>
    public int Pump(int maxPerFrame = 64)
    {
        if (maxPerFrame <= 0) return 0;
        int executed = 0;
        while (executed < maxPerFrame)
        {
            Action action;
            lock (_lock)
            {
                if (_queue.Count == 0) break;
                action = _queue.Dequeue();
            }
            try
            {
                action();
            }
            catch (Exception ex)
            {
                // 单个回调异常不应拖垮主线程泵，仅记录日志
                MelonLogger.Error($"MainThreadDispatcher callback failed: {ex}");
            }
            executed++;
        }
        return executed;
    }
}
