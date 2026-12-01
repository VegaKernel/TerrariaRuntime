using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using MonoMod.Utils;

namespace TerrariaRuntime.Patcher;

[MonoMod.MonoModIgnore]
internal static class TileRunDecoderEmitter
{
    internal static void Apply(ModuleDefinition module)
    {
        var worldFile = module.GetType("Terraria.IO.WorldFile");
        var original = worldFile.Methods.Single(m => m.Name == "LoadWorldTiles" && m.HasBody);
        var value = module.GetType("Terraria.TileData");
        var source = module.GetType("Terraria.ITileDataRuns");
        var grid = module.GetType("Terraria.Main").Fields.Single(f => f.Name == "tile");
        var method = original.Clone();
        method.Name = "LoadTileDataRuns";
        method.Attributes = MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig;
        method.DeclaringType = null;
        worldFile.Methods.Add(method);
        var provider = new ParameterDefinition("storage", ParameterAttributes.None, source);
        method.Parameters.Add(provider);
        var body = method.Body;
        body.SimplifyMacros();
        var il = body.GetILProcessor();
        var tile = body.Variables.Single(v => v.VariableType.FullName == "Terraria.ITile");
        tile.VariableType = value;
        var reads = body.Instructions.Where(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference m &&
            m.Name == "get_Item" && m.DeclaringType.FullName == grid.FieldType.FullName).ToArray();
        if (reads.Length != 2) throw new InvalidOperationException("Unexpected native tile decoder.");
        var first = reads[0];
        var x = first.Previous.Previous.Operand as VariableDefinition;
        var y = first.Previous.Operand as VariableDefinition;
        if (x == null || y == null || first.Previous.Previous.Previous.Operand is not FieldReference f || f.FullName != grid.FullName ||
            first.Next.OpCode != OpCodes.Stloc || first.Next.Operand != tile)
            throw new InvalidOperationException("Unexpected RLE head.");
        var loadGrid = first.Previous.Previous.Previous;
        loadGrid.OpCode = OpCodes.Ldarg;
        loadGrid.Operand = provider;
        first.Operand = source.Methods.Single(m => m.Name == "ReadTileForLoad");

        // All decisions about frames, liquid flags, world statistics and format versions remain native.
        // Replace the repeated CopyFrom loop after those decisions with one bounded provider operation.
        var copy = reads[1].Next.Next;
        var count = copy.Next.Operand as VariableDefinition;
        var condition = copy.Next.Next.Next.Next.Next;
        var branch = condition.Next.Next;
        if (copy.Operand is not MethodReference { Name: "CopyFrom" } || count == null ||
            condition.OpCode != OpCodes.Ldloc || condition.Operand != count || branch.OpCode != OpCodes.Bgt ||
            branch.Operand is not Instruction loop || loop.OpCode != OpCodes.Ldloc || loop.Operand != y ||
            branch.Next.OpCode != OpCodes.Ldloc || branch.Next.Operand != y)
            throw new InvalidOperationException("Unexpected RLE repeat loop.");
        for (var i = loop; i != branch.Next; i = i.Next) { i.OpCode = OpCodes.Nop; i.Operand = null; }
        // Multiple incoming branches target 'condition', including the zero-repeat case.
        var nextRow = branch.Next;
        void Add(Instruction i) => il.InsertBefore(nextRow, i);
        Add(il.Create(OpCodes.Ldarg, provider)); Add(il.Create(OpCodes.Ldloc, x)); Add(il.Create(OpCodes.Ldloc, y));
        Add(il.Create(OpCodes.Ldloc, count)); Add(il.Create(OpCodes.Ldloca, tile));
        Add(il.Create(OpCodes.Callvirt, source.Methods.Single(m => m.Name == "WriteTileRun")));
        Add(il.Create(OpCodes.Ldloc, count)); Add(il.Create(OpCodes.Ldc_I4_0)); Add(il.Create(OpCodes.Ble, nextRow));
        Add(il.Create(OpCodes.Ldloc, y)); Add(il.Create(OpCodes.Ldloc, count)); Add(il.Create(OpCodes.Add)); Add(il.Create(OpCodes.Stloc, y));

        foreach (var i in body.Instructions)
        {
            if (i.OpCode == OpCodes.Ldloc && i.Operand == tile) i.OpCode = OpCodes.Ldloca;
            if (i.Operand is not MethodReference call || call.DeclaringType.FullName != "Terraria.ITile") continue;
            if (call.Name.StartsWith("get_", StringComparison.Ordinal) || call.Name.StartsWith("set_", StringComparison.Ordinal))
            {
                var field = value.Fields.Single(v => string.Equals(v.Name, call.Name.Substring(4), StringComparison.OrdinalIgnoreCase));
                i.OpCode = call.Name[0] == 'g' ? OpCodes.Ldfld : OpCodes.Stfld;
                i.Operand = field;
            }
            else
            {
                i.OpCode = OpCodes.Call;
                i.Operand = value.Methods.Single(m => m.Name == call.Name && m.Parameters.Select(p => p.ParameterType.FullName)
                    .SequenceEqual(call.Parameters.Select(p => p.ParameterType.FullName)));
            }
        }
        body.OptimizeMacros();
        Dispatch(original, method, source, "get_CanLoadTileRuns");
    }

    internal static void Dispatch(MethodDefinition original, MethodDefinition specialization, TypeDefinition source, string condition)
    {
        var module = original.Module;
        var grid = module.GetType("Terraria.Main").Fields.Single(f => f.Name == "tile");
        var entry = original.Body.Instructions[0];
        var target = original.Body.GetILProcessor();
        var local = new VariableDefinition(source);
        original.Body.Variables.Add(local);
        void Prefix(Instruction i) => target.InsertBefore(entry, i);
        Prefix(target.Create(OpCodes.Ldsfld, grid));
        Prefix(target.Create(OpCodes.Isinst, source)); Prefix(target.Create(OpCodes.Stloc, local));
        Prefix(target.Create(OpCodes.Ldloc, local)); Prefix(target.Create(OpCodes.Brfalse, entry));
        Prefix(target.Create(OpCodes.Ldloc, local)); Prefix(target.Create(OpCodes.Callvirt, source.Methods.Single(m => m.Name == condition)));
        Prefix(target.Create(OpCodes.Brfalse, entry));
        if (original.HasThis) Prefix(target.Create(OpCodes.Ldarg_0));
        foreach (var p in original.Parameters) Prefix(target.Create(OpCodes.Ldarg, p));
        Prefix(target.Create(OpCodes.Ldloc, local)); Prefix(target.Create(OpCodes.Call, specialization)); Prefix(target.Create(OpCodes.Ret));
    }
}
