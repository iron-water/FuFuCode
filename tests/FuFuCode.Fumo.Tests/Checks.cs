namespace FuFuCode.Fumo.Tests;

internal sealed class CheckFailed(string name) : Exception("FAIL " + name);

internal sealed class Checks(Action<string>? output = null)
{
    private readonly Action<string> _output = output ?? Console.WriteLine;
    public int Passed { get; private set; }

    public void Check(bool condition, string name)
    {
        if (!condition) throw new CheckFailed(name);
        Passed++;
        _output("PASS " + name);
    }

    public void Merge(Checks other) => Passed += other.Passed;

    public void Equal<T>(T expected, T actual, string name)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new CheckFailed($"{name} (expected={expected}, actual={actual})");
        Passed++;
        _output("PASS " + name);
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
