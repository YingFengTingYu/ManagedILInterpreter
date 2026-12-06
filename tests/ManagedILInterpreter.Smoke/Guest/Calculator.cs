namespace Demo;

public static class Calculator
{
    private static int count;
    public static int Add(int left, int right) => PrivateLibrary.Operations.Sum(left, right);
    public static string Add(string? left, string? right) => left + right;
    public static string HostFile() => System.IO.File.ReadAllText("missing");
    public static int Next() => ++count;
    public static void Reset() => count = 0;
    public static int SumThrough(int maximum)
    {
        int sum = 0;
        for (int i = 0; i <= maximum; i++) sum += i;
        return sum;
    }
}
