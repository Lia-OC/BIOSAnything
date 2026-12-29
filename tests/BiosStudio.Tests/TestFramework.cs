using System.Reflection;

namespace BiosStudio.Tests;

[AttributeUsage(AttributeTargets.Method)]
public sealed class FactAttribute : Attribute
{
    public string? Skip { get; init; }
}

public sealed class AssertFailedException : Exception
{
    public AssertFailedException(string message) : base(message) { }
}

public static class Assert
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition)
            throw new AssertFailedException(message ?? "Expected condition to be true, but was false.");
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition)
            throw new AssertFailedException(message ?? "Expected condition to be false, but was true.");
    }

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertFailedException(message ?? $"Expected <{expected}>, actual <{actual}>.");
    }

    public static void NotEqual<T>(T notExpected, T actual, string? message = null)
    {
        if (EqualityComparer<T>.Default.Equals(notExpected, actual))
            throw new AssertFailedException(message ?? $"Did not expect <{notExpected}>.");
    }

    public static void Null(object? value, string? message = null)
    {
        if (value is not null)
            throw new AssertFailedException(message ?? $"Expected null, actual <{value}>.");
    }

    public static void NotNull(object? value, string? message = null)
    {
        if (value is null)
            throw new AssertFailedException(message ?? "Expected non-null value, actual null.");
    }

    public static void SequenceEqual<T>(ReadOnlySpan<T> expected, ReadOnlySpan<T> actual, string? message = null)
        where T : IEquatable<T>
    {
        if (!expected.SequenceEqual(actual))
            throw new AssertFailedException(message ?? $"Sequences differ (expected len={expected.Length}, actual len={actual.Length}).");
    }

    public static void Contains(string expectedSubstring, string actual, string? message = null)
    {
        if (actual == null || !actual.Contains(expectedSubstring, StringComparison.Ordinal))
            throw new AssertFailedException(message ?? $"Expected '{actual}' to contain '{expectedSubstring}'.");
    }

    public static void DoesNotContain(string unexpectedSubstring, string? actual, string? message = null)
    {
        if (actual != null && actual.Contains(unexpectedSubstring, StringComparison.Ordinal))
            throw new AssertFailedException(message ?? $"Expected '{actual}' NOT to contain '{unexpectedSubstring}'.");
    }

    public static TException Throws<TException>(Action action, string? message = null)
        where TException : Exception
    {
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
            throw new AssertFailedException(message ?? $"Expected {typeof(TException).Name}, but got {ex.GetType().Name}: {ex.Message}");
        }
        throw new AssertFailedException(message ?? $"Expected {typeof(TException).Name}, but no exception was thrown.");
    }
}

internal static class TestRunner
{
    public static int RunAll(Assembly assembly, string? filter = null)
    {
        int passed = 0, failed = 0, skipped = 0;

        var types = assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract)
            .OrderBy(t => t.FullName, StringComparer.Ordinal);

        foreach (var type in types)
        {
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .Where(m => m.GetCustomAttribute<FactAttribute>() != null)
                .OrderBy(m => m.Name, StringComparer.Ordinal);

            foreach (var method in methods)
            {
                string fullName = $"{type.Name}.{method.Name}";
                if (!string.IsNullOrEmpty(filter) && !fullName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;

                var attr = method.GetCustomAttribute<FactAttribute>()!;
                if (!string.IsNullOrEmpty(attr.Skip))
                {
                    skipped++;
                    Console.WriteLine($"[SKIP] {fullName} ({attr.Skip})");
                    continue;
                }

                try
                {
                    object? instance = method.IsStatic ? null : Activator.CreateInstance(type);
                    object? ret = method.Invoke(instance, null);
                    if (ret is Task t) t.GetAwaiter().GetResult();
                    if (instance is IDisposable d) d.Dispose();
                    passed++;
                    Console.WriteLine($"[PASS] {fullName}");
                }
                catch (TargetInvocationException tie) when (tie.InnerException != null)
                {
                    failed++;
                    Console.Error.WriteLine($"[FAIL] {fullName}: {tie.InnerException.Message}");
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.Error.WriteLine($"[FAIL] {fullName}: {ex.Message}");
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Test Summary: {passed} passed, {failed} failed, {skipped} skipped.");
        return failed == 0 ? 0 : 1;
    }
}
