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


    private static int frameState;
    private static System.Threading.CancellationTokenSource? frameCancel;
    public static int FrameResult() => frameState;
    public static void StartDelay()
    {
        frameState = 0;
        _ = DelayBody(System.Threading.CancellationToken.None);
    }
    public static void StartCancelableDelay()
    {
        frameState = 0;
        frameCancel = new System.Threading.CancellationTokenSource();
        _ = DelayBody(frameCancel.Token);
    }
    public static void CancelDelay() => frameCancel!.Cancel();

    private static async System.Threading.Tasks.Task DelayBody(System.Threading.CancellationToken token)
    {
        try
        {
            await System.Threading.Tasks.Task.Delay(100, token);
            frameState = 100;
        }
        catch (System.OperationCanceledException)
        {
            frameState = -1;
        }
    }
}
