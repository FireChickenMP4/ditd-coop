using System;
using System.Collections.Generic;
using System.Linq;

namespace DitdFramework;

/// <summary>
/// 线程安全的命令桥接注册表：外部测试桥（如 ProbeMod）可动态透传各 Mod 注册的控制指令，
/// 实现零耦合自动化测试，无需测试桥直接引用业务 Mod。
/// </summary>
public static class CommandBridgeRegistry
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Func<string[], string>> Handlers =
        new(StringComparer.OrdinalIgnoreCase);

    public static void Register(string command, Func<string[], string> handler)
    {
        if (string.IsNullOrWhiteSpace(command)) throw new ArgumentException("command is required", nameof(command));
        if (handler == null) throw new ArgumentNullException(nameof(handler));
        string key = command.Trim();
        lock (Sync) Handlers[key] = handler;
    }

    public static bool TryExecute(string command, string[] args, out string response)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            response = "ERR empty command";
            return false;
        }

        Func<string[], string>? handler;
        lock (Sync)
        {
            Handlers.TryGetValue(command.Trim(), out handler);
        }

        if (handler == null)
        {
            response = $"ERR unknown command '{command}'";
            return false;
        }

        try
        {
            response = handler(args ?? Array.Empty<string>()) ?? string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            response = $"ERR command '{command}' failed: {ex.Message}";
            return false;
        }
    }

    public static List<string> ListCommands()
    {
        lock (Sync)
        {
            return Handlers.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }
}
