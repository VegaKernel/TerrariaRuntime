using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using TerrariaRuntime.PatchEngine;

[Patch(PatchStage.PreMerge, "Adding opt-in bounded dedicated server tick pacing")]
[MonoMod.MonoModIgnore]
void PatchDedicatedTickPacing(AssemblyPatcher modder)
{
    var method = modder.Module.GetType("Terraria.Main").Methods.Single(m => m.Name == "DedServ" && m.Parameters.Count == 0);
    var body = method.Body;
    body.SimplifyMacros();
    var elapsed = body.Instructions.Where(i => Calls(i, "System.Diagnostics.Stopwatch", "get_Elapsed")).ToArray();
    var reset = body.Instructions.Single(i => Calls(i, "System.Diagnostics.Stopwatch", "Reset"));
    if (elapsed.Length != 2 || reset.Previous.OpCode != OpCodes.Ldloc ||
        elapsed[0].Previous.OpCode != OpCodes.Ldloc || !Equals(elapsed[0].Previous.Operand, reset.Previous.Operand))
        throw new InvalidOperationException("Unexpected dedicated tick stopwatch boundaries.");

    var loopHead = elapsed[0].Previous;
    var gate = body.Instructions.SkipWhile(i => i != elapsed[0]).TakeWhile(i => i != reset)
        .Single(i => i.OpCode == OpCodes.Blt_Un);
    var yield = (Instruction)gate.Operand;
    var condition = yield.Next.Next;
    if (yield.OpCode != OpCodes.Ldc_I4 || (int)yield.Operand != 0 ||
        !Calls(yield.Next, "System.Threading.Thread", "Sleep") ||
        condition.OpCode != OpCodes.Volatile || condition.Next.OpCode != OpCodes.Ldsfld ||
        condition.Next.Operand is not FieldReference disconnect || disconnect.Name != "Disconnect" ||
        condition.Next.Next.OpCode != OpCodes.Brfalse || condition.Next.Next.Operand != loopHead)
        throw new InvalidOperationException("Unexpected dedicated loop exit or yield.");
    var connected = body.Instructions.SkipWhile(i => i != reset).First(i =>
        i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference f &&
        f.DeclaringType.FullName == "Terraria.Netplay" && f.Name == "HasFullyConnectedClients");

    var resetStart = reset.Previous;
    var debtStore = resetStart.Previous;
    if (debtStore.OpCode != OpCodes.Stloc || debtStore.Operand is not VariableDefinition debt ||
        debt.VariableType.MetadataType != MetadataType.Double || debtStore.Previous.OpCode != OpCodes.Add)
        throw new InvalidOperationException("Unexpected dedicated tick debt variable.");

    var tail = elapsed[1].Next.Next.Next.Next;
    if (tail.OpCode != OpCodes.Ldloc || !Equals(tail.Operand, debt) ||
        tail.Next.OpCode != OpCodes.Add || tail.Next.Next.OpCode != OpCodes.Stloc)
        throw new InvalidOperationException("Unexpected dedicated post-tick scheduling.");
    // Preserve the existing dedicated-tick completion hook even if it is
    // installed before/after this independent patch. Insert *after* elapsed
    // and remaining-time computation instead of replacing the hook's anchor.
    tail = tail.Next.Next.Next;
    if (tail.OpCode != OpCodes.Ldloc)
        throw new InvalidOperationException("Unexpected dedicated sleep comparison.");
    var next = new VariableDefinition(modder.Module.TypeSystem.Double);
    var paced = new VariableDefinition(modder.Module.TypeSystem.Boolean);
    body.Variables.Add(next);
    body.Variables.Add(paced);
    body.InitLocals = true;
    double sample = 0, credit = 0;
    var wait = modder.GetMethodDefinition(() => TerrariaRuntime.DedicatedTickPacing.TryWait(ref sample, ref credit, default));
    var enabled = modder.GetFieldDefinition(() => TerrariaRuntime.DedicatedTickPacing.Enabled);

    var originalHead = Instruction.Create(OpCodes.Ldloc, (VariableDefinition)loopHead.Operand);
    loopHead.OpCode = OpCodes.Nop;
    loopHead.Operand = null;
    InsertAfter(loopHead,
        Instruction.Create(OpCodes.Ldsfld, enabled),
        Instruction.Create(OpCodes.Brfalse, originalHead),
        Instruction.Create(OpCodes.Ldloca, next),
        Instruction.Create(OpCodes.Ldloca, debt),
        Instruction.Create(OpCodes.Ldsfld, (FieldReference)connected.Operand),
        Instruction.Create(OpCodes.Call, wait),
        Instruction.Create(OpCodes.Dup),
        Instruction.Create(OpCodes.Stloc, paced),
        Instruction.Create(OpCodes.Brfalse, originalHead),
        Instruction.Create(OpCodes.Volatile),
        Instruction.Create(OpCodes.Ldsfld, disconnect),
        Instruction.Create(OpCodes.Brtrue, condition),
        Instruction.Create(OpCodes.Br, resetStart),
        originalHead);

    var originalTail = Instruction.Create(OpCodes.Ldloc, (VariableDefinition)tail.Operand);
    tail.OpCode = OpCodes.Nop;
    tail.Operand = null;
    InsertAfter(tail, Instruction.Create(OpCodes.Ldloc, paced), Instruction.Create(OpCodes.Brtrue, condition), originalTail);
    // The condition's fall-through is the normal dedicated loop shutdown.
    // Keep all existing world-stopping/save hooks and dispose the local waiter first.
    var exit = condition.Next.Next.Next;
    var originalExit = Instruction.Create(OpCodes.Nop);
    originalExit.OpCode = exit.OpCode;
    originalExit.Operand = exit.Operand;
    exit.OpCode = OpCodes.Nop;
    exit.Operand = null;
    InsertAfter(exit,
        Instruction.Create(OpCodes.Call, modder.GetMethodDefinition(() => TerrariaRuntime.DedicatedTickPacing.EndWait())),
        originalExit);
    body.OptimizeMacros();

    void InsertAfter(Instruction anchor, params Instruction[] instructions)
    {
        var il = body.GetILProcessor();
        foreach (var instruction in instructions)
        {
            il.InsertAfter(anchor, instruction);
            anchor = instruction;
        }
    }

    static bool Calls(Instruction instruction, string type, string name) =>
        instruction.Operand is MethodReference method && method.DeclaringType.FullName == type && method.Name == name &&
        (instruction.OpCode == OpCodes.Call || instruction.OpCode == OpCodes.Callvirt);
}

namespace TerrariaRuntime
{
    /// <summary>
    /// Optional connected-world timer. A monotonic target advances at 60 Hz,
    /// but missed whole periods do not become a backlog of game updates.
    /// Native idle/network-only updates retain their original scheduling.
    /// </summary>
    internal static class DedicatedTickPacing
    {
        internal static readonly bool Enabled = Environment.GetEnvironmentVariable("TERRARIARUNTIME_DEDICATED_TICK_PACING") == "1";
        private static readonly double Period = Stopwatch.Frequency / 60d;
        [ThreadStatic] private static SafeWaitHandle? windowsTimer;
        [ThreadStatic] private static bool timerAttempted;

        internal static bool TryWait(ref double target, ref double vanillaCredit, bool connected)
        {
            if (!Enabled) return false;
            if (!connected)
            {
                if (target != 0)
                {
                    target = 0;
                    vanillaCredit = 0;
                    EndWait();
                }
                return false;
            }

            // When waking an idle server, do not inherit idle timer debt.
            vanillaCredit = 0;
            long now = Stopwatch.GetTimestamp();
            if (target == 0) target = now;

            while (target > now)
            {
                var remaining = (target - now) * 1000 / Stopwatch.Frequency;
                // Positive wait, not repeated Thread.Sleep(0) or busy polling.
                // Recheck against the monotonic clock to handle early wake-ups.
                if (!TryWaitWindows(remaining))
                    Thread.Sleep(Math.Max(1, (int)Math.Ceiling(remaining)));
                now = Stopwatch.GetTimestamp();
            }
            target = NextTarget(target, now, Period);
            return true;
        }

        // Preserve the phase if less than one period late. Otherwise advance
        // from now, not from an obsolete target. Exposed only internally so
        // deterministic qualification can test missed-deadline semantics.
        internal static double NextTarget(double target, double now, double period)
        {
            double next = target + period;
            return next <= now ? now + period : next;
        }

        /// <summary>Release only this dedicated thread's waiter, never change system timer resolution.</summary>
        internal static void EndWait()
        {
            windowsTimer?.Dispose();
            windowsTimer = null;
            timerAttempted = false;
        }

        private static bool TryWaitWindows(double milliseconds)
        {
            // A normal Windows Sleep may round 1 ms to the ~15.6 ms clock interval.
            // A local waitable timer avoids that jitter without timeBeginPeriod or spin.
            if (!timerAttempted)
            {
                timerAttempted = true;
                if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
                {
                    windowsTimer = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero,
                        0x2 /* CREATE_WAITABLE_TIMER_HIGH_RESOLUTION */,
                        0x100002 /* SYNCHRONIZE | TIMER_MODIFY_STATE */);
                    if (windowsTimer.IsInvalid)
                    {
                        windowsTimer.Dispose();
                        windowsTimer = null;
                    }
                }
            }
            if (windowsTimer is not { } timer) return false;
            long due = -Math.Max(1, (long)Math.Ceiling(milliseconds * TimeSpan.TicksPerMillisecond));
            if (SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            {
                uint result = WaitForSingleObject(timer, 100);
                // A timed-out wait is followed by another monotonic clock check.
                if (result is 0 or 0x102) return true;
            }
            timer.Dispose();
            windowsTimer = null;
            return false;
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period,
            IntPtr callback, IntPtr argument, [MarshalAs(UnmanagedType.Bool)] bool resume);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
    }
}
