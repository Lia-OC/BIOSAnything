using System.Reflection;

namespace BiosStudio.Tests;

internal static class Program
{
    private static int Main(string[] args)
    {
        string? filter = args.Length > 0 ? args[0] : null;
        return TestRunner.RunAll(Assembly.GetExecutingAssembly(), filter);
    }
}
