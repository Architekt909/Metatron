using System.Runtime.CompilerServices;

namespace Metatron.Tests;

/// <summary>
/// Raises the ThreadPool's minimum worker/completion-port floor for the whole test run, once, at assembly load.
/// Several contract tests are deliberately sync-over-async at teardown — they block a pool thread on
/// <c>GetAwaiter().GetResult()</c> / <c>Task.WaitAll</c> while asserting the async write port — and xUnit runs
/// dozens of such classes in parallel while CsCheck fans property cases across every core. With the default floor
/// (= processor count) and the pool's throttled ~1-2-threads/second injection, a saturated box can reach a state
/// where every worker is blocked waiting on a continuation that has no free worker left to run it: textbook
/// ThreadPool STARVATION. It shows as a silent multi-minute hang with every worker busy and no monitor-lock cycle
/// (so not a deadlock). Pre-seeding a high floor gives the pool enough ready threads to run those continuations
/// immediately, so sync-over-async blocking cannot wedge the run. Test-only and product-neutral: the shipped
/// library never calls SetMinThreads, so this changes harness scheduling only, not any behavior under test.
/// </summary>
internal static class TestThreadPoolConfig
{
    [ModuleInitializer]
    internal static void RaiseThreadPoolFloor()
    {
        // Only ever RAISE the floor (never lower a host that already configured more). 256 sits comfortably above
        // the suite's measured peak of about 53 managed threads in the starvation state above, with headroom for
        // future blocking tests.
        ThreadPool.GetMinThreads(out var workerThreads, out var completionPortThreads);
        ThreadPool.SetMinThreads(Math.Max(workerThreads, 256), Math.Max(completionPortThreads, 256));
    }
}
