using System.Diagnostics;
using BetterScene.Core.Displays;
using Xunit;

namespace BetterScene.Core.Tests;

public sealed class DdcGateTests
{
    [Fact]
    public async Task Urgent_write_preempts_multi_step_background_scan()
    {
        var gate = new DdcGate();
        var step1Started = new ManualResetEventSlim(false);
        var urgentDone = new ManualResetEventSlim(false);
        int completedBeforeUrgent = 0;
        int totalStepsCompleted = 0;

        Task background = Task.Run(() =>
        {
            for (int i = 0; i < 10; i++)
            {
                int index = i;
                bool ok = gate.TryRunBackgroundStep(5000, () =>
                {
                    if (index == 0) step1Started.Set();
                    Thread.Sleep(50);
                    Interlocked.Increment(ref totalStepsCompleted);
                    return true;
                });
                Assert.True(ok);
            }
        });

        Assert.True(step1Started.Wait(2000));

        var sw = Stopwatch.StartNew();
        bool acquired = gate.TryRunUrgent(2000, null, () =>
        {
            completedBeforeUrgent = Volatile.Read(ref totalStepsCompleted);
            urgentDone.Set();
        });
        sw.Stop();

        Assert.True(acquired);
        Assert.True(urgentDone.IsSet);
        Assert.True(completedBeforeUrgent <= 2, $"expected urgent write to preempt early, but {completedBeforeUrgent} steps ran first");
        Assert.True(sw.ElapsedMilliseconds < 250, $"expected urgent write to preempt quickly, took {sw.ElapsedMilliseconds}ms");

        await background.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(10, totalStepsCompleted);
    }

    [Fact]
    public async Task Gate_keeps_all_ddc_operations_strictly_serial()
    {
        var gate = new DdcGate();
        int active = 0;
        int maxActive = 0;

        void EnterWork()
        {
            int now = Interlocked.Increment(ref active);
            int prev;
            do
            {
                prev = Volatile.Read(ref maxActive);
                if (now <= prev) break;
            } while (Interlocked.CompareExchange(ref maxActive, now, prev) != prev);

            Thread.Sleep(5);
            Interlocked.Decrement(ref active);
        }

        var tasks = new List<Task>();
        for (int i = 0; i < 4; i++)
        {
            tasks.Add(Task.Run(() =>
            {
                for (int j = 0; j < 10; j++)
                {
                    Assert.True(gate.TryRunBackgroundStep(5000, () => { EnterWork(); return true; }));
                }
            }));

            tasks.Add(Task.Run(() =>
            {
                for (int j = 0; j < 10; j++)
                {
                    Assert.True(gate.TryRunUrgent(5000, null, EnterWork));
                }
            }));
        }

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, maxActive);
    }
}
