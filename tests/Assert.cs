global using static ArcaneSync.Tests.Assert;

namespace ArcaneSync.Tests;

static class Assert
{
    public static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("Check failed: " + message);
    }

    public static void Equal<T>(T expected, T actual) => Check(Equals(expected, actual), $"expected {expected}, got {actual}");

    public static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }
}
