namespace FuFuCode.Host.Tests;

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

    public void Throws<TException>(Action action, string name) where TException : Exception
    {
        try { action(); }
        catch (TException)
        {
            Check(true, name);
            return;
        }
        throw new CheckFailed(name + " (expected " + typeof(TException).Name + ")");
    }

    public async Task ThrowsAsync<TException>(Func<Task> action, string name) where TException : Exception
    {
        try { await action(); }
        catch (TException)
        {
            Check(true, name);
            return;
        }
        throw new CheckFailed(name + " (expected " + typeof(TException).Name + ")");
    }

    public async Task<TException?> CapturesAsync<TException>(Func<Task> action) where TException : Exception
    {
        try { await action(); }
        catch (TException error) { return error; }
        return null;
    }
}
