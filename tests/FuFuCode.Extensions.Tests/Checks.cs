namespace FuFuCode.Extensions.Tests;

internal sealed class CheckFailed(string name) : Exception("FAIL " + name);

internal sealed class Checks
{
    public int Passed { get; private set; }

    public void Check(bool condition, string name)
    {
        if (!condition) throw new CheckFailed(name);
        Passed++;
        Console.WriteLine("PASS " + name);
    }

    public void Equal<T>(T expected, T actual, string name)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new CheckFailed($"{name} (expected={expected}, actual={actual})");
        Passed++;
        Console.WriteLine("PASS " + name);
    }
}
