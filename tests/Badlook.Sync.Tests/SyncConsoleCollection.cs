namespace Badlook.Sync.Tests;

// Console.Out is process-wide. Do not capture output from other tests.
[CollectionDefinition("Sync console", DisableParallelization = true)]
public sealed class SyncConsoleCollection
{
    public static async Task<string> CaptureAsync(Func<Task> action)
    {
        using var output = new StringWriter();
        var original = Console.Out;
        try
        {
            Console.SetOut(output);
            await action();
            return output.ToString();
        }
        finally
        {
            Console.SetOut(original);
        }
    }
}
