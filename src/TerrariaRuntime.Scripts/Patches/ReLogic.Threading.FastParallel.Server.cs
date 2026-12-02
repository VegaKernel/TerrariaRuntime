using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using ReLogic.Threading;

#pragma warning disable CS0626

namespace ReLogic.Threading
{
    // Preserve the existing native method (and its calling convention) for A/B
    // qualification. The replacement is opt-in until multi-world tests pass.
    public static class patch_FastParallel
    {
        public static extern void orig_For(int fromInclusive, int toExclusive, ParallelForAction action, object? context = null);

        public static void For(int fromInclusive, int toExclusive, ParallelForAction action, object? context = null)
        {
            if (!TerrariaRuntime.DedicatedFastParallel.Enabled)
            {
                orig_For(fromInclusive, toExclusive, action, context);
                return;
            }
            TerrariaRuntime.DedicatedFastParallel.Run(fromInclusive, toExclusive, action, context, FastParallel.ForceTasksOnCallingThread);
        }
    }
}

namespace TerrariaRuntime
{
    /// <summary>
    /// Server-side alternative to native FastParallel's priority escalation and spin barrier.
    /// Uses the same contiguous partitions and retains calling-thread execution of the first range.
    /// </summary>
    internal static class DedicatedFastParallel
    {
        internal static readonly bool Enabled = Environment.GetEnvironmentVariable("TERRARIARUNTIME_FASTPARALLEL_WAIT") == "1";

        internal static void Run(int fromInclusive, int toExclusive, ParallelForAction action, object? context, bool callingThreadOnly)
        {
            long span = (long)toExclusive - fromInclusive;
            if (span == 0) return;
            if (span < 0 || span > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(toExclusive));
            ArgumentNullException.ThrowIfNull(action);

            int count = (int)span;
            int ranges = callingThreadOnly ? 1 : Math.Min(Math.Max(Environment.ProcessorCount - 1, 1), count);
            if (ranges == 1)
            {
                action(fromInclusive, toExclusive, context);
                return;
            }

            var batch = new Batch(action, context, ranges);
            int size = count / ranges;
            int remainder = count % ranges;
            int end = toExclusive;
            // Same range boundaries as the original engine. Queue higher ranges
            // first; the lowest range is still evaluated by the calling thread.
            for (int i = ranges - 1; i > 0; --i)
            {
                int start = end - size - (i < remainder ? 1 : 0);
                var range = new Range(batch, start, end);
                try
                {
                    if (!ThreadPool.QueueUserWorkItem(static item => item.Invoke(), range, preferLocal: false))
                        range.Invoke();
                }
                catch (Exception error)
                {
                    // The work item was not queued. Retire its slot as failed;
                    // still join every already-queued item before propagating.
                    batch.Record(error);
                    batch.Complete();
                }
                end = start;
            }

            new Range(batch, fromInclusive, end).Invoke();
            batch.Join();
        }

        private readonly struct Range(Batch batch, int start, int end)
        {
            internal void Invoke()
            {
                try { batch.Action(start, end, batch.Context); }
                catch (Exception error) { batch.Record(error); }
                finally { batch.Complete(); }
            }
        }

        private sealed class Batch(ParallelForAction action, object? context, int count)
        {
            private readonly object gate = new();
            private int pending = count;
            private ExceptionDispatchInfo? failure;
            internal readonly ParallelForAction Action = action;
            internal readonly object? Context = context;

            internal void Record(Exception error) =>
                Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);

            internal void Complete()
            {
                if (Interlocked.Decrement(ref pending) == 0)
                {
                    lock (gate) Monitor.Pulse(gate);
                }
            }

            internal void Join()
            {
                bool reported = false;
                // Only the waiter and the final worker acquire this lock. The
                // predicate and pulse share the gate, so completion before
                // Monitor.Wait is not a lost wake-up.
                while (true)
                {
                    bool timedOut;
                    lock (gate)
                    {
                        if (Volatile.Read(ref pending) == 0) break;
                        try { timedOut = !Monitor.Wait(gate, 10_000); }
                        catch (ThreadInterruptedException error)
                        {
                            // The barrier still owns in-flight ranges even if the caller is interrupted.
                            Record(error);
                            timedOut = false;
                        }
                    }
                    if (timedOut && !reported && Volatile.Read(ref pending) != 0)
                    {
                        reported = true;
                        // Do not abandon still-running ranges: they may own
                        // mutable tiles. A timeout is diagnosis, not permission
                        // to return to the engine before the barrier is reached.
                        try
                        {
                            ThreadPool.GetAvailableThreads(out int available, out _);
                            Console.Error.WriteLine($"TerrariaRuntime FastParallel is still waiting: ranges={Volatile.Read(ref pending)}, pool_pending={ThreadPool.PendingWorkItemCount}, pool_available={available}.");
                        }
                        catch (Exception) { /* Diagnostics cannot release the barrier. */ }
                    }
                }
                failure?.Throw();
            }
        }
    }
}
