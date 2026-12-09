namespace Wp7Guest;

public static class Entry
{
    public static int Run(int left, int right) => left + right;

    public static int GenericLoopAndCatch(int count)
    {
        if (count < 0)
        {
            try { throw new System.ArgumentOutOfRangeException(nameof(count)); }
            catch (System.ArgumentOutOfRangeException) { return -1; }
        }

        var values = new System.Collections.Generic.List<int>();
        for (var i = 1; i <= count; i++)
            values.Add(i);

        var sum = 0;
        for (var i = 0; i < values.Count; i++)
            sum += values[i];
        return sum;
    }
}
