namespace RecursiveAI.OneVideo.Tests;

/// <summary>Counts what a warm piece of work allocates on this thread.</summary>
internal static class Allocations
{
    /// <summary>
    /// The fewest bytes one of several runs allocated. The runtime allocates now and then on its own account, when it compiles a
    /// method again or a collection has emptied a shared pool; an allocation of ours is there in every run.
    /// </summary>
    public static long Fewest(Action run, int runs = 5)
    {
        long fewest = long.MaxValue;
        for (int i = 0; i < runs && fewest != 0; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            run();
            fewest = Math.Min(fewest, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return fewest;
    }
}
