using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using MonoMod.Utils;

namespace TerrariaRuntime.Patcher;

// Specialize audited native read-only tile locals without changing branch decisions.
[MonoMod.MonoModIgnore]
internal static class TileReadOnlyLocalEmitter
{
    internal static void Apply(ModuleDefinition module)
    {
        ApplyBiome(module);
        ApplyCensus(module);
        ApplySight(module);
        ApplyFairyScan(module);
    }

    private static void ApplyFairyScan(ModuleDefinition module)
    {
        var original = module.GetType("Terraria.GameContent.Events.MysticLogFairiesEvent").Methods.Single(m => m.Name == "ScanWholeOverworldForLogs");
        var data = module.GetType("Terraria.TileData");
        var snapshots = module.GetType("Terraria.ITileDataSnapshots");
        var (method, provider) = CloneWithProvider(original, snapshots);
        var body = method.Body;
        var instructions = body.Instructions.ToArray();
        var tile = body.Variables.Single(v => v.VariableType.FullName == "Terraria.ITile");
        var lookup = instructions.Single(IsGridRead);
        var root = FindGridRoot(lookup);
        var store = lookup.Next;
        if (store.OpCode != OpCodes.Stloc || store.Operand != tile ||
            instructions.Any(i => i.Operand is Instruction target && target == store ||
                i.Operand is Instruction[] targets && targets.Contains(store)))
            throw new InvalidOperationException("Unexpected native fairy log source tile.");
        // The scan reads active/type/liquid consecutively. Its second phase
        // resolves matching stumps through the original native method.
        RewriteReads(instructions.Where(i => i.Operand == tile && i != store).ToArray(), tile, data, expected: 3);
        tile.VariableType = data;
        root.OpCode = OpCodes.Ldarg;
        root.Operand = provider;
        lookup.OpCode = OpCodes.Ldloca;
        lookup.Operand = tile;
        store.OpCode = OpCodes.Callvirt;
        store.Operand = snapshots.Methods.Single(m => m.Name == "TryReadTileData");
        var il = body.GetILProcessor();
        var branch = il.Create(OpCodes.Brtrue, store.Next);
        var missing = il.Create(OpCodes.Ldnull);
        il.InsertAfter(store, branch);
        il.InsertAfter(branch, missing);
        il.InsertAfter(missing, il.Create(OpCodes.Throw));
        body.OptimizeMacros();
        TileRunDecoderEmitter.Dispatch(original, method, snapshots, "get_CanEncodeTileValues");
    }

    private static void ApplyBiome(ModuleDefinition module)
    {
        var original = module.GetType("Terraria.WorldGen").Methods.Single(m => m.Name == "SpreadGrassWalls" && m.HasBody);
        var data = module.GetType("Terraria.TileData");
        var snapshots = module.GetType("Terraria.ITileDataSnapshots");
        var method = original.Clone();
        method.DeclaringType = null;
        method.Name = "SpreadGrassWallsValues";
        method.Attributes = MethodAttributes.Private | MethodAttributes.HideBySig |
            (original.IsStatic ? MethodAttributes.Static : 0);
        original.DeclaringType.Methods.Add(method);
        var provider = new ParameterDefinition("storage", ParameterAttributes.None, snapshots);
        method.Parameters.Add(provider);
        var body = method.Body;
        body.SimplifyMacros();
        var il = body.GetILProcessor();
        var tile = body.Variables.Single(v => v.VariableType.FullName == "Terraria.ITile");
        tile.VariableType = data;
        var instructions = body.Instructions.ToArray();
        var store = instructions.Single(i => i.OpCode == OpCodes.Stloc && i.Operand == tile);
        var lookup = store.Previous;
        var root = lookup.Previous.Previous.Previous;
        if (lookup.Operand is not MethodReference { Name: "get_Item", DeclaringType.FullName: "TerrariaRuntime.ICollection`1<Terraria.ITile>" } ||
            root.Operand is not FieldReference { Name: "tile", DeclaringType.FullName: "Terraria.Main" })
            throw new InvalidOperationException("Unexpected native biome source tile.");
        if (instructions.Any(i => i.Operand is Instruction target && target == store ||
            i.Operand is Instruction[] targets && targets.Contains(store)))
            throw new InvalidOperationException("Unexpected branch into biome source assignment.");

        // The only calls that can write tiles are the three terminal conversion branches.
        foreach (var call in instructions.Where(i => i.Operand is MethodReference m && m.DeclaringType.FullName == "Terraria.WorldGen"))
        {
            var called = (MethodReference)call.Operand;
            if (called.Name is not ("InWorld" or "get_genRand" or "Convert") ||
                called.Name == "Convert" && call.Next.OpCode != OpCodes.Ret)
                throw new InvalidOperationException("Unexpected side effect in native biome source scan.");
        }

        RewriteReads(instructions.Where(i => i.Operand == tile && i != store).ToArray(), tile, data, expected: 12);
        root.OpCode = OpCodes.Ldarg;
        root.Operand = provider;
        lookup.OpCode = OpCodes.Ldloca;
        lookup.Operand = tile;
        store.OpCode = OpCodes.Callvirt;
        store.Operand = snapshots.Methods.Single(m => m.Name == "TryReadTileData");
        var ready = store.Next;
        var branch = il.Create(OpCodes.Brtrue, ready);
        var missing = il.Create(OpCodes.Ldnull);
        il.InsertAfter(store, branch);
        il.InsertAfter(branch, missing);
        il.InsertAfter(missing, il.Create(OpCodes.Throw));
        body.OptimizeMacros();
        TileRunDecoderEmitter.Dispatch(original, method, snapshots, "get_CanEncodeTileValues");
    }

    private static void ApplyCensus(ModuleDefinition module)
    {
        var original = module.GetType("Terraria.WorldGen").Methods.Single(m => m.Name == "CountTiles" && m.Parameters.Count == 1);
        var data = module.GetType("Terraria.TileData");
        var snapshots = module.GetType("Terraria.ITileDataSnapshots");
        var (method, provider) = CloneWithProvider(original, snapshots);
        var body = method.Body;
        var il = body.GetILProcessor();
        var instructions = body.Instructions.ToArray();
        var lookup = instructions.Single(IsGridRead);
        var store = lookup.Next;
        var local = store.Operand as VariableDefinition;
        var test = store.Next;
        var branch = test.Next;
        if (store.OpCode != OpCodes.Stloc || local?.VariableType.FullName != "Terraria.ITile" ||
            test.OpCode != OpCodes.Ldloc || test.Operand != local || branch.OpCode != OpCodes.Brtrue ||
            branch.Operand is not Instruction countFields)
            throw new InvalidOperationException("Unexpected native census lookup.");

        var root = FindGridRoot(lookup);
        var column = lookup.Previous;
        if (column.OpCode != OpCodes.Ldloc || column.Operand is not VariableDefinition y ||
            lookup.Previous.Previous.OpCode != OpCodes.Ldarg || lookup.Previous.Previous.Operand != method.Parameters[0])
            throw new InvalidOperationException("Unexpected native census coordinates.");
        var missingStore = countFields.Previous;
        if (missingStore.OpCode != OpCodes.Stloc || missingStore.Operand != local ||
            !instructions.SkipWhile(i => i != branch).TakeWhile(i => i != countFields)
                .Any(i => i.Operand is MethodReference m && m.Name == "InvokeCreate"))
            throw new InvalidOperationException("Unexpected native census missing-cell allocation.");
        var value = new VariableDefinition(data);
        body.Variables.Add(value);
        var reads = instructions.Where(i => i.Operand == local && i != store && i != test && i != missingStore).ToArray();
        RewriteReads(reads, value, data, expected: 4);

        root.OpCode = OpCodes.Ldarg;
        root.Operand = provider;
        lookup.OpCode = OpCodes.Ldloca;
        lookup.Operand = value;
        var read = snapshots.Methods.Single(m => m.Name == "TryReadTileData");
        store.OpCode = OpCodes.Callvirt;
        store.Operand = read;
        test.OpCode = OpCodes.Nop;
        test.Operand = null;

        // The missing-cell branch keeps vanilla creation and assignment. Read the
        // resulting cell only after that branch has completed.
        void Add(Instruction i) => il.InsertBefore(countFields, i);
        Add(il.Create(OpCodes.Ldarg, provider));
        Add(il.Create(OpCodes.Ldarg, method.Parameters[0]));
        Add(il.Create(OpCodes.Ldloc, y));
        Add(il.Create(OpCodes.Ldloca, value));
        Add(il.Create(OpCodes.Callvirt, read));
        Add(il.Create(OpCodes.Brtrue, countFields));
        Add(il.Create(OpCodes.Ldnull));
        Add(il.Create(OpCodes.Throw));
        body.OptimizeMacros();

        // Column zero can broadcast the alignment results before its scan.
        // Keep that callback-bearing path on the original method.
        var entry = original.Body.Instructions[0];
        TileRunDecoderEmitter.Dispatch(original, method, snapshots, "get_CanEncodeTileValues");
        var prefix = original.Body.Instructions[0];
        var target = original.Body.GetILProcessor();
        target.InsertBefore(prefix, target.Create(OpCodes.Ldarg_0));
        target.InsertBefore(prefix, target.Create(OpCodes.Brfalse, entry));
    }

    private static void ApplySight(ModuleDefinition module)
    {
        var original = module.GetType("Terraria.Collision").Methods.Single(m => m.Name == "CanHitLine" && m.Parameters.Count == 6);
        var data = module.GetType("Terraria.TileData");
        var snapshots = module.GetType("Terraria.ITileDataSnapshots");
        var (method, provider) = CloneWithProvider(original, snapshots);
        var body = method.Body;
        var il = body.GetILProcessor();
        var instructions = body.Instructions.ToArray();
        // There are no world-mutating calls between the cached reads and their
        // scalar consumers. The native exception handlers and bounds logic stay intact.
        if (instructions.Any(i => i.Operand is MethodReference m &&
            m.DeclaringType.FullName is not ("Terraria.ITile" or "System.Math" or "TerrariaRuntime.ICollection`1<Terraria.ITile>")))
            throw new InvalidOperationException("Unexpected native sight side effect.");
        var locals = body.Variables.Where(v => v.VariableType.FullName == "Terraria.ITile").ToArray();
        if (locals.Length != 7) throw new InvalidOperationException("Unexpected native sight locals.");
        var lookups = instructions.Where(IsGridRead).ToArray();
        if (lookups.Length != 14) throw new InvalidOperationException("Unexpected native sight lookup count.");
        var read = snapshots.Methods.Single(m => m.Name == "TryReadTileData");
        // Each native branch checks all cells for presence, then reloads the
        // same coordinates into locals. Capture the values during the first
        // checks; no callback or coordinate mutation occurs within these blocks.
        ApplySightBlock(lookups.AsSpan(0, 3).ToArray(), lookups.AsSpan(3, 3).ToArray());
        ApplySightBlock(lookups.AsSpan(6, 3).ToArray(), lookups.AsSpan(9, 3).ToArray());
        ApplySightBlock(lookups.AsSpan(12, 1).ToArray(), lookups.AsSpan(13, 1).ToArray());
        if (locals.Any(v => v.VariableType.FullName == "Terraria.ITile"))
            throw new InvalidOperationException("Unconverted native sight local.");
        body.OptimizeMacros();
        TileRunDecoderEmitter.Dispatch(original, method, snapshots, "get_CanEncodeTileValues");

        void ApplySightBlock(Instruction[] checks, Instruction[] cached)
        {
            var checkRoots = checks.Select(FindGridRoot).ToArray();
            var cachedRoots = cached.Select(FindGridRoot).ToArray();
            var interior = instructions.SkipWhile(i => i != checkRoots[0]).Skip(1)
                .TakeWhile(i => i != cached[^1].Next.Next).ToHashSet();
            var permitted = checks.Select(i => i.Next).ToHashSet();
            if (instructions.Any(i => !permitted.Contains(i) &&
                (i.Operand is Instruction target && interior.Contains(target) ||
                 i.Operand is Instruction[] targets && targets.Any(interior.Contains))) ||
                body.ExceptionHandlers.Any(h => interior.Contains(h.TryStart) || interior.Contains(h.TryEnd) ||
                    interior.Contains(h.HandlerStart) || interior.Contains(h.HandlerEnd) || interior.Contains(h.FilterStart)))
                throw new InvalidOperationException("Unexpected control flow into native sight reads.");
            for (int index = 0; index < checks.Length; index++)
            {
                var branch = checks[index].Next;
                var nextRoot = index + 1 < checks.Length ? checkRoots[index + 1] : cachedRoots[0];
                if (branch.OpCode != OpCodes.Brtrue || branch.Operand != nextRoot ||
                    branch.Next.OpCode != OpCodes.Ldc_I4 || (int)branch.Next.Operand != 0 ||
                    branch.Next.Next.OpCode != OpCodes.Stloc ||
                    branch.Next.Next.Operand is not VariableDefinition result || result.VariableType.MetadataType != MetadataType.Boolean ||
                    branch.Next.Next.Next.OpCode != OpCodes.Leave || branch.Next.Next.Next.Next != nextRoot)
                    throw new InvalidOperationException("Unexpected native sight presence branch.");
                if (index + 1 < cached.Length && cached[index].Next.Next != cachedRoots[index + 1])
                    throw new InvalidOperationException("Non-contiguous cached sight lookups.");
            }
            var checkKeys = checks.Select((lookup, index) => CoordinateKey(checkRoots[index], lookup)).ToArray();
            var taken = new bool[checks.Length];
            for (int index = 0; index < cached.Length; index++)
            {
                var lookup = cached[index];
                var store = lookup.Next;
                if (store.OpCode != OpCodes.Stloc || store.Operand is not VariableDefinition local ||
                    !locals.Contains(local) || local.VariableType.FullName != "Terraria.ITile")
                    throw new InvalidOperationException("Unexpected cached sight tile.");
                int match = Array.IndexOf(checkKeys, CoordinateKey(cachedRoots[index], lookup));
                if (match < 0 || taken[match]) throw new InvalidOperationException("Mismatched native sight coordinates.");
                taken[match] = true;
                RewriteReads(instructions.Where(i => i.Operand == local && i != store).ToArray(), local, data, expected: 4);
                local.VariableType = data;
                checkRoots[match].OpCode = OpCodes.Ldarg;
                checkRoots[match].Operand = provider;
                checks[match].OpCode = OpCodes.Ldloca;
                checks[match].Operand = local;
                il.InsertAfter(checks[match], il.Create(OpCodes.Callvirt, read));

                // Keep instruction identities: a successful final presence
                // check branches to the first now-empty cached read.
                for (var i = cachedRoots[index]; i != store.Next; i = i.Next)
                {
                    i.OpCode = OpCodes.Nop;
                    i.Operand = null;
                }
            }
        }
    }

    private static string CoordinateKey(Instruction root, Instruction lookup)
    {
        var parts = new System.Collections.Generic.List<string>();
        for (var i = root.Next; i != lookup; i = i.Next)
        {
            var operand = i.Operand switch
            {
                VariableDefinition v => "local" + v.Index,
                ParameterDefinition p => "arg" + p.Index,
                int constant => constant.ToString(System.Globalization.CultureInfo.InvariantCulture),
                null => string.Empty,
                _ => throw new InvalidOperationException("Unexpected coordinate operand.")
            };
            parts.Add(i.OpCode.Name + ":" + operand);
        }
        return string.Join("|", parts);
    }

    private static (MethodDefinition Method, ParameterDefinition Provider) CloneWithProvider(MethodDefinition original, TypeDefinition snapshots)
    {
        var method = original.Clone();
        method.DeclaringType = null;
        method.Name = original.Name + "Values";
        method.Attributes = MethodAttributes.Private | MethodAttributes.HideBySig |
            (original.IsStatic ? MethodAttributes.Static : 0);
        original.DeclaringType.Methods.Add(method);
        var provider = new ParameterDefinition("storage", ParameterAttributes.None, snapshots);
        method.Parameters.Add(provider);
        method.Body.SimplifyMacros();
        return (method, provider);
    }

    private static bool IsGridRead(Instruction i) => i.OpCode == OpCodes.Callvirt &&
        i.Operand is MethodReference { Name: "get_Item", DeclaringType.FullName: "TerrariaRuntime.ICollection`1<Terraria.ITile>" };

    private static Instruction FindGridRoot(Instruction lookup)
    {
        if (!IsGridRead(lookup)) throw new InvalidOperationException("Expected native tile lookup.");
        var root = lookup.Previous;
        while (root != null && root.OpCode.Code is Code.Ldloc or Code.Ldarg or Code.Ldc_I4 or Code.Add or Code.Sub)
            root = root.Previous;
        if (root?.Operand is not FieldReference { Name: "tile", DeclaringType.FullName: "Terraria.Main" })
            throw new InvalidOperationException("Unexpected native tile lookup coordinates.");
        return root;
    }

    private static void RewriteReads(Instruction[] reads, VariableDefinition local, TypeDefinition data, int expected)
    {
        if (reads.Length != expected) throw new InvalidOperationException($"Expected {expected} scalar tile reads, found {reads.Length}.");
        foreach (var i in reads)
        {
            if (i.OpCode != OpCodes.Ldloc || i.Next.OpCode != OpCodes.Callvirt ||
                i.Next.Operand is not MethodReference m || m.DeclaringType.FullName != "Terraria.ITile" ||
                m.HasParameters || m.Name is not ("get_wall" or "get_type" or "get_liquid" or "active" or "inActive"))
                throw new InvalidOperationException("Native tile local escaped.");
            i.OpCode = OpCodes.Ldloca;
            i.Operand = local;
            if (m.Name.StartsWith("get_", StringComparison.Ordinal))
            {
                i.Next.OpCode = OpCodes.Ldfld;
                i.Next.Operand = data.Fields.Single(f => string.Equals(f.Name, m.Name.Substring(4), StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                i.Next.OpCode = OpCodes.Call;
                i.Next.Operand = data.Methods.Single(v => v.Name == m.Name && !v.HasParameters);
            }
        }
    }
}
