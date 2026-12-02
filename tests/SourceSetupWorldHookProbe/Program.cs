using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Terraria;
using Terraria.ID;
using TerrariaRuntime;
using System.Text.Json;
using GameMain = Terraria.Main;
using WorldHooks = HookEvents.Terraria.WorldGen;
using ProjectileHooks = HookEvents.Terraria.Projectile;

if (args is ["verify", string legacy])
{
    VerifyContracts(legacy);
    return;
}
if (args is not ["serve", string report, string phase, .. string[] serverArgs] ||
    phase is not ("generate" or "load"))
    throw new ArgumentException("Usage: verify <legacyRuntime.dll> | serve <report.json> <generate|load> <local native server arguments>");
using var observer = new WorldFixture(report, phase);
observer.Attach();
(typeof(Terraria.Program).Assembly.EntryPoint ?? throw new InvalidOperationException("No source candidate entry point."))
    .Invoke(null, [serverArgs]);
observer.VerifyStopped();

static void Require(bool condition, string error)
{
    if (!condition) throw new InvalidOperationException(error);
}

static void VerifyContracts(string legacyPath)
{
    using var legacy = ModuleDefinition.ReadModule(legacyPath);
    using var source = ModuleDefinition.ReadModule(typeof(Terraria.Program).Assembly.Location);
    var hooks = new (string Owner, string Name)[]
    {
        ("WorldGen", "GenerateWorld"), ("WorldGen", "nextCount"), ("WorldGen", "StartHardmode"),
        ("WorldGen", "TileFrame"), ("WorldGen", "KillTile"), ("WorldGen", "WaterCheck"),
        ("Projectile", "Damage_TryUsingPowders")
    };
    foreach (var (owner, name) in hooks)
    {
        string nativeName = "Terraria." + owner;
        string hookName = "HookEvents.Terraria." + owner;
        string original = "terraria_runtime_hook_" + name;
        var oldNative = legacy.GetType(nativeName);
        var newNative = source.GetType(nativeName);
        var oldHook = legacy.GetType(hookName);
        var newHook = source.GetType(hookName);
        var oldArgs = oldHook.NestedTypes.Single(t => t.Name == name + "EventArgs");
        var newArgs = newHook.NestedTypes.Single(t => t.Name == name + "EventArgs");
        var oldEvent = oldHook.Events.Single(e => e.Name == name);
        var newEvent = newHook.Events.Single(e => e.Name == name);
        Require(TypeName(oldEvent.EventType) == TypeName(newEvent.EventType), $"Event type mismatch: {owner}.{name}");
        Require(oldArgs.Fields.Select(f => f.Name + ":" + TypeName(f.FieldType)).Order().SequenceEqual(
            newArgs.Fields.Select(f => f.Name + ":" + TypeName(f.FieldType)).Order()), $"Event fields mismatch: {owner}.{name}");
        Require(newArgs.Fields.All(f => f.IsPublic), $"Event fields hidden: {owner}.{name}");
        Compare(oldArgs.NestedTypes.Single(t => t.Name == "OriginalMethodDelegate").Methods.Single(m => m.Name == "Invoke"),
                newArgs.NestedTypes.Single(t => t.Name == "OriginalMethodDelegate").Methods.Single(m => m.Name == "Invoke"));
        Compare(oldHook.Methods.Single(m => m.Name == "Invoke" + name), newHook.Methods.Single(m => m.Name == "Invoke" + name));
        Compare(oldNative.Methods.Single(m => m.Name == original), newNative.Methods.Single(m => m.Name == original));
        var wrapper = newNative.Methods.Single(m => m.Name == name);
        Compare(oldNative.Methods.Single(m => m.Name == name), wrapper);

        var body = wrapper.Body.Instructions;
        var branch = body.First(i => i.OpCode.FlowControl == FlowControl.Cond_Branch);
        // The snapshot is loaded first; non-null proceeds into the hook path.
        // Every no-subscriber path reaches the direct original and returns
        // before any event args/delegate construction or boxing.
        Require(branch.OpCode.Code is Code.Brtrue or Code.Brtrue_S, $"Unexpected wrapper branch: {name}");
        int subscribed = body.IndexOf((Instruction)branch.Operand);
        var direct = body.Take(subscribed).ToArray();
        var snapshot = newHook.Methods.Single(m => m.Name == "Get" + name + "SubscriberSnapshot");
        Require(snapshot.Body.Instructions.All(i => i.OpCode.Code is Code.Ldsfld or Code.Ret),
            $"Subscriber snapshot isn't a direct event read: {name}");
        Require(direct.Any(i => i.OpCode.Code == Code.Call && i.Operand is MethodReference m && m.Name == original) &&
                direct.Any(i => i.OpCode.Code == Code.Ret) &&
                direct.All(i => i.OpCode.Code is not (Code.Newobj or Code.Box or Code.Newarr)),
                $"No-subscriber path allocates or misses native continuation: {name}");
        Console.WriteLine($"{owner}.{name}: source signature + allocation-free direct branch PASS");
    }

    var nextCount = source.GetType("Terraria.WorldGen").Methods.Single(m => m.Name == "terraria_runtime_hook_nextCount");
    Require(nextCount.Body.Instructions.Count(i => i.Operand is MethodReference m &&
        m.DeclaringType.FullName == "Terraria.WorldGen" && m.Name == "nextCount") == 4,
        "Native recursive nextCount no longer passes the same hook boundary.");
    Console.WriteLine("PASS all seven generated world/projectile source contracts.");

    static string TypeName(TypeReference type)
    {
        if (type is GenericInstanceType generic)
        {
            // Existing HookDelegate metadata spells its generic parameters in
            // the name; a C# source class uses conventional arity metadata.
            string name = generic.ElementType.FullName.Split('`', '<')[0];
            return name + "<" + string.Join(",", generic.GenericArguments.Select(TypeName)) + ">";
        }
        return type.FullName;
    }

    static void Compare(MethodDefinition a, MethodDefinition b)
    {
        Require(a.IsStatic == b.IsStatic && a.IsPublic == b.IsPublic && TypeName(a.ReturnType) == TypeName(b.ReturnType) &&
                a.Parameters.Count == b.Parameters.Count, $"Method shape mismatch: {a.FullName}");
        for (int index = 0; index < a.Parameters.Count; index++)
        {
            var x = a.Parameters[index];
            var y = b.Parameters[index];
            Require(x.Name == y.Name && TypeName(x.ParameterType) == TypeName(y.ParameterType) &&
                    x.IsOptional == y.IsOptional && (!x.IsOptional ||
                        x.HasConstant == y.HasConstant && Equals(x.Constant, y.Constant)),
                    $"Parameter mismatch: {a.FullName} ({x.Name})");
        }
    }
}

sealed class WorldFixture(string report, string phase) : IDisposable
{
    private int generate, nextCount, frame, kill, water, waterOriginal;
    private bool generationSucceeded, ready, stopped;

    public void Attach()
    {
        WorldHooks.GenerateWorld += Generate;
        WorldHooks.nextCount += FirstCount;
        WorldHooks.TileFrame += FirstFrame;
        WorldHooks.KillTile += FirstKill;
        WorldHooks.WaterCheck += Water;
        Hooks.Main.DedicatedWorldReady += Ready;
        Hooks.Main.DedicatedWorldStopping += Stopping;
    }

    private void Generate(object? sender, WorldHooks.GenerateWorldEventArgs args)
    {
        Check(sender is null && args.ContinueExecution && args.OriginalMethod is not null, "Invalid generation event.");
        Interlocked.Increment(ref generate);
        args.ContinueExecution = false;
        generationSucceeded = args.HookReturnValue = args.OriginalMethod!(args.customProgressObject, args.customController);
    }

    // Observe the first natural invocation only: hot world-generation passes
    // then run through the ordinary unsubscribed native continuation.
    private void FirstCount(object? _, WorldHooks.nextCountEventArgs args)
    {
        Interlocked.Increment(ref nextCount);
        WorldHooks.nextCount -= FirstCount;
        Check(args.ContinueExecution && args.OriginalMethod is not null, "Invalid cave-count continuation.");
    }

    private void FirstFrame(object? _, WorldHooks.TileFrameEventArgs args)
    {
        Interlocked.Increment(ref frame);
        WorldHooks.TileFrame -= FirstFrame;
        Check(args.ContinueExecution && args.OriginalMethod is not null, "Invalid frame continuation.");
    }

    private void FirstKill(object? _, WorldHooks.KillTileEventArgs args)
    {
        Interlocked.Increment(ref kill);
        WorldHooks.KillTile -= FirstKill;
        Check(args.ContinueExecution && args.OriginalMethod is not null, "Invalid break continuation.");
    }

    private void Water(object? sender, WorldHooks.WaterCheckEventArgs args)
    {
        Check(sender is null && args.ContinueExecution && args.OriginalMethod is not null, "Invalid liquid continuation.");
        Interlocked.Increment(ref water);
        args.ContinueExecution = false;
        args.OriginalMethod!();
        Interlocked.Increment(ref waterOriginal);
    }

    private void Ready()
    {
        Check(!ready && !stopped, "Invalid world-ready notification.");
        ready = true;
        DetachStartup();
        Check(phase == "generate" ? generate == 1 && generationSucceeded : generate == 0,
            "Generation invocation/return did not match the native lifecycle.");
        Check(water == waterOriginal, "A startup liquid continuation was not completed.");

        bool reloadedRemoved = false;
        if (phase == "load")
        {
            int x = int.Parse(Environment.GetEnvironmentVariable("SOURCE_HOOK_REMOVED_X")!);
            int y = int.Parse(Environment.GetEnvironmentVariable("SOURCE_HOOK_REMOVED_Y")!);
            reloadedRemoved = !GameMain.tile[x, y].active();
            Check(reloadedRemoved, "Saved ordinary tile removal was not reloaded.");
        }

        var a = FindTerrain(null);
        var b = FindTerrain(a);
        int calls = 0;
        EventHandler<WorldHooks.GenerateWorldEventArgs> suppressGeneration = (_, args) =>
        { calls++; args.HookReturnValue = false; args.ContinueExecution = false; };
        WorldHooks.GenerateWorld += suppressGeneration;
        try
        {
            Check(!WorldGen.GenerateWorld() && calls == 1, "Generation cancellation/return override failed.");
        }
        finally { WorldHooks.GenerateWorld -= suppressGeneration; }

        calls = 0;
        bool hardmodeBefore = GameMain.hardMode;
        EventHandler<WorldHooks.StartHardmodeEventArgs> suppressHardmode = (_, args) =>
        {
            Check(!args.force && args.OriginalMethod is not null, "Hardmode arguments changed.");
            calls++; args.ContinueExecution = false;
        };
        WorldHooks.StartHardmode += suppressHardmode;
        try
        {
            WorldGen.StartHardmode();
            Check(calls == 1 && GameMain.hardMode == hardmodeBefore, "Hardmode cancellation changed world state.");
        }
        finally { WorldHooks.StartHardmode -= suppressHardmode; }

        // CountTiles resets its native counters. Cancellation returns zero;
        // forwarding changed coordinates to a valid edge tile reaches the
        // ordinary native boundary count without traversing a large cave.
        calls = 0;
        EventHandler<WorldHooks.nextCountEventArgs> suppressCount = (_, args) =>
        { Check(args.x == a.X && args.y == a.Y, "Cave-count arguments changed."); calls++; args.ContinueExecution = false; };
        WorldHooks.nextCount += suppressCount;
        try { Check(WorldGen.countTiles(a.X, a.Y) == 0 && calls == 1, "Cave-count cancellation failed."); }
        finally { WorldHooks.nextCount -= suppressCount; }
        calls = 0;
        EventHandler<WorldHooks.nextCountEventArgs> redirectCount = (_, args) =>
        { calls++; args.x = 1; args.y = 1; };
        WorldHooks.nextCount += redirectCount;
        try { Check(WorldGen.countTiles(a.X, a.Y) == WorldGen.maxTileCount && calls == 1, "Changed cave-count coordinates were ignored."); }
        finally { WorldHooks.nextCount -= redirectCount; }

        calls = 0;
        void Frame(object? sender, WorldHooks.TileFrameEventArgs args)
        {
            Check(sender is null && args.i == a.X && args.j == a.Y, "Frame arguments changed.");
            WorldHooks.TileFrame -= Frame;
            calls++;
            args.noBreak = true;
            args.ContinueExecution = false;
            args.OriginalMethod(args.i, args.j, args.resetFrame, args.noBreak);
        }
        WorldHooks.TileFrame += Frame;
        try { WorldGen.TileFrame(a.X, a.Y); Check(calls == 1, "Explicit frame continuation failed."); }
        finally { WorldHooks.TileFrame -= Frame; }

        calls = 0;
        EventHandler<WorldHooks.KillTileEventArgs> cancelBreak = (_, args) =>
        { calls++; args.ContinueExecution = false; };
        WorldHooks.KillTile += cancelBreak;
        try
        {
            WorldGen.KillTile(a.X, a.Y, noItem: true);
            Check(calls == 1 && GameMain.tile[a.X, a.Y].active(), "Cancelled break changed ordinary terrain.");
        }
        finally { WorldHooks.KillTile -= cancelBreak; }
        calls = 0;
        void RedirectBreak(object? sender, WorldHooks.KillTileEventArgs args)
        {
            Check(sender is null && args.i == a.X && args.j == a.Y, "Break arguments changed.");
            WorldHooks.KillTile -= RedirectBreak;
            calls++;
            args.i = b.X; args.j = b.Y; args.noItem = true;
        }
        WorldHooks.KillTile += RedirectBreak;
        try
        {
            WorldGen.KillTile(a.X, a.Y, noItem: true);
            Check(calls == 1 && GameMain.tile[a.X, a.Y].active() && !GameMain.tile[b.X, b.Y].active(),
                "Changed break coordinates did not reach the native method.");
        }
        finally { WorldHooks.KillTile -= RedirectBreak; }

        // An ordinary arrow is not a powder transformation. Verify the real
        // wrapper and exact instance/Rectangle signature without changing NPCs.
        var arrow = new Projectile { type = ProjectileID.WoodenArrowFriendly };
        var rectangle = new Rectangle(a.X * 16, a.Y * 16, 16, 16);
        calls = 0;
        HookEvents.HookDelegate<Projectile, ProjectileHooks.Damage_TryUsingPowdersEventArgs> powder = (sender, args) =>
        {
            Check(ReferenceEquals(sender, arrow) && args.projRectangle == rectangle, "Projectile sender/rectangle changed.");
            calls++;
            args.projRectangle = rectangle;
            args.ContinueExecution = false;
            args.OriginalMethod(args.projRectangle);
        };
        ProjectileHooks.Damage_TryUsingPowders += powder;
        try { arrow.Damage_TryUsingPowders(rectangle); Check(calls == 1, "Powder hook continuation failed."); }
        finally { ProjectileHooks.Damage_TryUsingPowders -= powder; }

        // Select native no-op paths only. Both flags below are restored before
        // the live world begins updates; no hardmode transition is executed.
        int previousCount = WorldGen.numTileCount;
        long allocated;
        try
        {
            GameMain.hardMode = true;
            WorldGen.numTileCount = WorldGen.maxTileCount;
            for (int i = 0; i < 10_000; i++) CallNoOps(a, b, arrow, rectangle);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100_000; i++) CallNoOps(a, b, arrow, rectangle);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally { GameMain.hardMode = hardmodeBefore; WorldGen.numTileCount = previousCount; }
        Check(allocated == 0, "Unsubscribed native no-op wrapper paths allocate managed heap data.");
        SaveReport(report, new
        {
            Phase = phase, GenerationCalls = generate, GenerationSucceeded = generationSucceeded,
            StartupNextCount = nextCount, StartupTileFrame = frame, StartupKillTile = kill,
            StartupWaterCheck = water, WaterOriginalCalls = waterOriginal,
            BehaviorChecksPassed = true, RemovedX = b.X, RemovedY = b.Y, ReloadedRemovedTile = reloadedRemoved,
            DirectCalls = 500_000, DirectAllocatedBytes = allocated
        });
    }

    private static void CallNoOps(Point a, Point removed, Projectile arrow, Rectangle rectangle)
    {
        WorldGen.nextCount(a.X, a.Y);
        WorldGen.StartHardmode();
        WorldGen.TileFrame(1, 1);
        WorldGen.KillTile(removed.X, removed.Y, noItem: true);
        arrow.Damage_TryUsingPowders(rectangle);
    }

    private static Point FindTerrain(Point? previous)
    {
        for (int y = Math.Max(10, GameMain.spawnTileY + 10);
             y < Math.Min(GameMain.maxTilesY - 10, GameMain.spawnTileY + 160); y++)
        for (int x = Math.Max(10, GameMain.spawnTileX - 90);
             x < Math.Min(GameMain.maxTilesX - 10, GameMain.spawnTileX + 90); x++)
        {
            if (previous is Point p && Math.Abs(p.X - x) + Math.Abs(p.Y - y) < 8) continue;
            var tile = GameMain.tile[x, y];
            if (!tile.active() || tile.type is not (TileID.Dirt or TileID.Stone) || tile.liquid != 0) continue;
            bool ordinary = true;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                var adjacent = GameMain.tile[x + dx, y + dy];
                if (adjacent.liquid != 0 || adjacent.active() && adjacent.type is not (TileID.Dirt or TileID.Stone))
                    ordinary = false;
            }
            if (ordinary) return new Point(x, y);
        }
        throw new InvalidOperationException("No suitable ordinary terrain in disposable world.");
    }

    private void Stopping() { Check(ready && !stopped, "Invalid stopping notification."); stopped = true; }

    public void VerifyStopped()
    {
        Check(ready && stopped && File.Exists(report), "Native server did not complete lifecycle tests.");
        SaveReport(report + ".stopped", new { Stopped = true });
    }

    private void DetachStartup()
    {
        WorldHooks.GenerateWorld -= Generate;
        WorldHooks.nextCount -= FirstCount;
        WorldHooks.TileFrame -= FirstFrame;
        WorldHooks.KillTile -= FirstKill;
        WorldHooks.WaterCheck -= Water;
    }

    public void Dispose()
    {
        DetachStartup();
        Hooks.Main.DedicatedWorldReady -= Ready;
        Hooks.Main.DedicatedWorldStopping -= Stopping;
    }

    private static void Check(bool condition, string error)
    { if (!condition) throw new InvalidOperationException(error); }

    private static void SaveReport(string path, object data)
    {
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(data));
        File.Move(temporary, path, overwrite: false);
    }
}
