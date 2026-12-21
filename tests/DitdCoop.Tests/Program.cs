using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace DitdCoop.Tests;

public static class Program
{
    public static async Task<int> Main()
    {
        List<MethodInfo> tests = typeof(Program).Assembly
            .GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .Where(m => m.GetCustomAttribute<FactAttribute>() != null)
                .Select(m => (Type: t, Method: m)))
            .OrderBy(x => x.Type.FullName)
            .ThenBy(x => x.Method.Name)
            .Select(x => x.Method)
            .ToList();

        int passed = 0;
        int failed = 0;

        foreach (MethodInfo method in tests)
        {
            string name = $"{method.DeclaringType?.Name}.{method.Name}";
            try
            {
                object? instance = method.IsStatic ? null : Activator.CreateInstance(method.DeclaringType!);
                object? result = method.Invoke(instance, null);
                if (result is Task task) await task.ConfigureAwait(false);
                Console.WriteLine($"[PASS] {name}");
                passed++;
            }
            catch (Exception ex)
            {
                Exception actual = ex is TargetInvocationException { InnerException: not null } tie ? tie.InnerException! : ex;
                Console.WriteLine($"[FAIL] {name}: {actual.GetType().Name}: {actual.Message}");
                failed++;
            }
        }

        Console.WriteLine($"Summary: total={tests.Count} passed={passed} failed={failed}");
        return failed == 0 ? 0 : 1;
    }
}
