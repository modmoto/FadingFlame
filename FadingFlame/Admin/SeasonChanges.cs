using System;
using System.Threading;
using System.Threading.Tasks;

namespace FadingFlame.Admin;

// Keep enrollment edits, draft generation and release in order within the web application.
internal static class SeasonChanges
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    internal static async Task Run(Func<Task> operation)
    {
        await Gate.WaitAsync();
        try { await operation(); }
        finally { Gate.Release(); }
    }
}
