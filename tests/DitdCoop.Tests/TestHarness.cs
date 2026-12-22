using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace DitdCoop.Tests;

[AttributeUsage(AttributeTargets.Method)]
public sealed class FactAttribute : Attribute
{
}

public sealed class AssertException : Exception
{
    public AssertException(string message) : base(message) { }
}

public static class Assert
{
    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            string detail = $"expected <{Format(expected)}>, actual <{Format(actual)}>";
            throw new AssertException(message == null ? detail : $"{message}: {detail}");
        }
    }

    public static void Contains<T>(T expected, IEnumerable<T> collection, string? message = null)
    {
        if (collection == null) throw new AssertException(message ?? "collection is null");
        foreach (T item in collection)
        {
            if (EqualityComparer<T>.Default.Equals(item, expected)) return;
        }
        throw new AssertException(message ?? $"expected collection to contain <{Format(expected)}>");
    }

    public static T Single<T>(IEnumerable<T> collection, string? message = null)
    {
        if (collection == null) throw new AssertException(message ?? "collection is null");
        int count = 0;
        T? only = default;
        foreach (T item in collection)
        {
            only = item;
            count++;
        }
        if (count != 1) throw new AssertException(message ?? $"expected exactly 1 item, got {count}");
        return only!;
    }

    public static void True(bool condition, string? message = null)
    {
        if (!condition) throw new AssertException(message ?? "expected condition to be true");
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition) throw new AssertException(message ?? "expected condition to be false");
    }

    public static void NotNull<T>(T? value, string? message = null) where T : class
    {
        if (value == null) throw new AssertException(message ?? "expected non-null value");
    }

    public static void Null<T>(T? value, string? message = null) where T : class
    {
        if (value != null) throw new AssertException(message ?? "expected null value");
    }

    public static TException Throws<TException>(Action action, string? message = null) where TException : Exception
    {
        if (action == null) throw new ArgumentNullException(nameof(action));
        try
        {
            action();
        }
        catch (TException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            string detail = $"expected {typeof(TException).Name}, got {ex.GetType().Name}: {ex.Message}";
            throw new AssertException(message == null ? detail : $"{message}: {detail}");
        }
        string none = $"expected {typeof(TException).Name} but no exception was thrown";
        throw new AssertException(message == null ? none : $"{message}: {none}");
    }

    public static async Task<TException> ThrowsAsync<TException>(Func<Task> action, string? message = null) where TException : Exception
    {
        if (action == null) throw new ArgumentNullException(nameof(action));
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (TException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            string detail = $"expected {typeof(TException).Name}, got {ex.GetType().Name}: {ex.Message}";
            throw new AssertException(message == null ? detail : $"{message}: {detail}");
        }
        string none = $"expected {typeof(TException).Name} but no exception was thrown";
        throw new AssertException(message == null ? none : $"{message}: {none}");
    }

    private static string Format<T>(T value) => value == null ? "null" : value.ToString() ?? string.Empty;
}
