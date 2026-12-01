using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace TerrariaRuntime.Patcher;

// Specialize non-escaping native scalar operations. Unknown instruction shapes remain unchanged.
[MonoMod.MonoModIgnore]
internal static class NativeTileReadEmitter
{
    internal static void Apply(ModuleDefinition module)
    {
        var source = module.GetType("Terraria.ITileDataReads");
        var grid = new GenericInstanceType(module.GetType("TerrariaRuntime.ICollection`1"));
        var tile = module.GetType("Terraria.ITile");
        grid.GenericArguments.Add(tile);
        var get = new MethodReference("get_Item", grid.ElementType.GenericParameters[0], grid) { HasThis = true };
        get.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        get.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        var bridge = new TypeDefinition("TerrariaRuntime", "NativeTileReads",
            TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.NotPublic, module.TypeSystem.Object);
        module.Types.Add(bridge);
        Dictionary<string, MethodDefinition> readers = new();
        foreach (var (name, operation) in new[] { ("get_type","ReadType"), ("get_wall","ReadWall"), ("get_liquid","ReadLiquid"), ("active","ReadActive") })
        {
            var scalar = tile.Methods.Single(m => m.Name == name && !m.HasParameters);
            var fast = source.Methods.Single(m => m.Name == operation);
            var method = new MethodDefinition(operation, MethodAttributes.Static | MethodAttributes.Assembly, scalar.ReturnType);
            bridge.Methods.Add(method);
            method.Parameters.Add(new ParameterDefinition(grid));
            method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            var il = method.Body.GetILProcessor();
            var fallback = Instruction.Create(OpCodes.Pop);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, source);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brfalse_S, fallback);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, fast);
            il.Emit(OpCodes.Ret);
            il.Append(fallback);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, get);
            il.Emit(OpCodes.Callvirt, scalar);
            il.Emit(OpCodes.Ret);
            readers[name] = method;
        }
        var values = module.GetType("Terraria.TileData");
        var snapshots = module.GetType("Terraria.ITileDataSnapshots");
        var presence = CreatePresenceReader(module, bridge, grid, get, values, snapshots);
        foreach (var operation in tile.Methods.Where(m => !m.HasParameters &&
            m.ReturnType.MetadataType is MetadataType.Boolean or MetadataType.Byte or MetadataType.UInt16 or MetadataType.Int16 or MetadataType.Int32))
        {
            if (readers.ContainsKey(operation.Name)) continue;
            var field = operation.Name.StartsWith("get_", StringComparison.Ordinal)
                ? values.Fields.SingleOrDefault(f => string.Equals(f.Name, operation.Name.Substring(4), StringComparison.OrdinalIgnoreCase))
                : null;
            var valueMethod = values.Methods.SingleOrDefault(m => m.Name == operation.Name && !m.HasParameters &&
                m.ReturnType.FullName == operation.ReturnType.FullName);
            if (field == null && valueMethod == null) continue;
            var method = new MethodDefinition("Read_" + operation.Name, MethodAttributes.Static | MethodAttributes.Assembly, operation.ReturnType);
            bridge.Methods.Add(method);
            method.Parameters.Add(new ParameterDefinition(grid));
            method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            method.Body.InitLocals = true;
            var provider = new VariableDefinition(snapshots);
            var data = new VariableDefinition(values);
            method.Body.Variables.Add(provider);
            method.Body.Variables.Add(data);
            var il = method.Body.GetILProcessor();
            var fallback = Instruction.Create(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Isinst, snapshots); il.Emit(OpCodes.Stloc, provider);
            il.Emit(OpCodes.Ldloc, provider); il.Emit(OpCodes.Brfalse, fallback);
            il.Emit(OpCodes.Ldloc, provider); il.Emit(OpCodes.Callvirt, snapshots.Methods.Single(m => m.Name == "get_CanEncodeTileValues"));
            il.Emit(OpCodes.Brfalse, fallback);
            il.Emit(OpCodes.Ldloc, provider); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldloca, data);
            il.Emit(OpCodes.Callvirt, snapshots.Methods.Single(m => m.Name == "TryReadTileData"));
            il.Emit(OpCodes.Brfalse, fallback);
            il.Emit(OpCodes.Ldloca, data);
            if (field != null) il.Emit(OpCodes.Ldfld, field);
            else il.Emit(OpCodes.Call, valueMethod!);
            il.Emit(OpCodes.Ret);
            il.Append(fallback);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Callvirt, get);
            il.Emit(OpCodes.Callvirt, operation); il.Emit(OpCodes.Ret);
            readers[operation.Name] = method;
        }

        var mutations = module.GetType("Terraria.ITileDataMutations");
        var mutationType = module.GetType("Terraria.TileDataMutation");
        var names = mutationType.Fields.Where(f => f.HasConstant).ToDictionary(f => f.Name, f => (int)f.Constant);
        Dictionary<string, MethodDefinition> writers = new();
        foreach (var operation in tile.Methods.Where(m => m.Parameters.Count == 1 && m.ReturnType.MetadataType == MetadataType.Void))
        {
            string name = operation.Name.StartsWith("set_", StringComparison.Ordinal) ? operation.Name.Substring(4) : operation.Name;
            name = name == "inActive" ? "Inactive" : char.ToUpperInvariant(name[0]) + name.Substring(1);
            if (!names.TryGetValue(name, out int kind)) continue;
            var parameter = operation.Parameters[0].ParameterType;
            var method = new MethodDefinition("Write_" + operation.Name, MethodAttributes.Static | MethodAttributes.Assembly, module.TypeSystem.Void);
            bridge.Methods.Add(method);
            method.Parameters.Add(new ParameterDefinition(grid));
            method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
            method.Parameters.Add(new ParameterDefinition(parameter));
            var il = method.Body.GetILProcessor();
            var fallback = Instruction.Create(OpCodes.Pop);
            var original = Instruction.Create(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Isinst, mutations); il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brfalse, fallback);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldc_I4, kind); il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Callvirt, mutations.Methods.Single(m => m.Name == "TryMutateTileData"));
            il.Emit(OpCodes.Brfalse, original); il.Emit(OpCodes.Ret);
            il.Append(fallback); il.Append(original);
            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Callvirt, get);
            il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Callvirt, operation); il.Emit(OpCodes.Ret);
            writers.Add(operation.Name, method);
        }

        int sites = 0, writes = 0, presenceChecks = 0;
        foreach (var type in module.GetTypes().Where(t => t.Namespace == "Terraria" || t.Namespace.StartsWith("Terraria.", StringComparison.Ordinal)))
        foreach (var method in type.Methods)
        {
            if (!method.HasBody || IsSpecializedByWorldCodec(method.Name)) continue;
            var body = method.Body;
            var targets = new HashSet<Instruction>();
            foreach (var i in body.Instructions)
            {
                if (i.Operand is Instruction target) targets.Add(target);
                if (i.Operand is Instruction[] targetsOfSwitch) targets.UnionWith(targetsOfSwitch);
            }
            foreach (var h in body.ExceptionHandlers)
            {
                targets.Add(h.TryStart); targets.Add(h.TryEnd); targets.Add(h.HandlerStart);
                targets.Add(h.HandlerEnd); targets.Add(h.FilterStart);
            }
            foreach (var i in body.Instructions)
            {
                if (i.OpCode != OpCodes.Callvirt || i.Operand is not MethodReference indexer ||
                    indexer.Name != "get_Item" || indexer.DeclaringType.FullName != grid.FullName ||
                    i.Next is not { } next || targets.Contains(next)) continue;
                if (next.OpCode.Code is Code.Brfalse or Code.Brfalse_S or Code.Brtrue or Code.Brtrue_S)
                {
                    i.OpCode = OpCodes.Call;
                    i.Operand = presence;
                    presenceChecks++;
                    continue;
                }
                if (next.OpCode == OpCodes.Ldnull && next.Next is { } compare && !targets.Contains(compare) &&
                    compare.OpCode.Code is Code.Ceq or Code.Cgt_Un)
                {
                    i.OpCode = OpCodes.Call;
                    i.Operand = presence;
                    next.OpCode = OpCodes.Ldc_I4_0;
                    next.Operand = null;
                    presenceChecks++;
                    continue;
                }
                // Only a literal constant can be moved before the indexer's evaluation.
                // No callback, field read, conversion or branch is relocated.
                if (next.OpCode.Code is Code.Ldc_I4 or Code.Ldc_I4_S or Code.Ldc_I4_M1 or
                    Code.Ldc_I4_0 or Code.Ldc_I4_1 or Code.Ldc_I4_2 or Code.Ldc_I4_3 or Code.Ldc_I4_4 or
                    Code.Ldc_I4_5 or Code.Ldc_I4_6 or Code.Ldc_I4_7 or Code.Ldc_I4_8)
                {
                    var write = next.Next;
                    if (write != null && !targets.Contains(write) && write.OpCode == OpCodes.Callvirt &&
                        write.Operand is MethodReference setter && setter.DeclaringType.FullName == tile.FullName &&
                        setter.Parameters.Count == 1 && writers.TryGetValue(setter.Name, out var writer))
                    {
                        i.OpCode = OpCodes.Nop; i.Operand = null;
                        write.OpCode = OpCodes.Call; write.Operand = writer;
                        writes++;
                    }
                    continue;
                }
                if (next.OpCode != OpCodes.Callvirt ||
                    next.Operand is not MethodReference call || call.DeclaringType.FullName != tile.FullName ||
                    call.HasParameters || !readers.TryGetValue(call.Name, out var reader)) continue;
                i.OpCode = OpCodes.Call;
                i.Operand = reader;
                next.OpCode = OpCodes.Nop;
                next.Operand = null;
                sites++;
            }
        }
        if (sites == 0) throw new InvalidOperationException("No native tile reads matched.");
        Console.WriteLine($"[TerrariaRuntime] Specialized {sites} scalar reads, {writes} scalar writes and {presenceChecks} presence checks.");
    }

    private static MethodDefinition CreatePresenceReader(ModuleDefinition module, TypeDefinition bridge, TypeReference grid,
        MethodReference get, TypeDefinition values, TypeDefinition snapshots)
    {
        var method = new MethodDefinition("HasTile", MethodAttributes.Static | MethodAttributes.Assembly, module.TypeSystem.Boolean);
        bridge.Methods.Add(method);
        method.Parameters.Add(new ParameterDefinition(grid));
        method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
        method.Body.InitLocals = true;
        var provider = new VariableDefinition(snapshots);
        var value = new VariableDefinition(values);
        method.Body.Variables.Add(provider);
        method.Body.Variables.Add(value);
        var il = method.Body.GetILProcessor();
        var fallback = Instruction.Create(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Isinst, snapshots); il.Emit(OpCodes.Stloc, provider);
        il.Emit(OpCodes.Ldloc, provider); il.Emit(OpCodes.Brfalse, fallback);
        il.Emit(OpCodes.Ldloc, provider); il.Emit(OpCodes.Callvirt, snapshots.Methods.Single(m => m.Name == "get_CanEncodeTileValues"));
        il.Emit(OpCodes.Brfalse, fallback);
        il.Emit(OpCodes.Ldloc, provider); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldloca, value);
        il.Emit(OpCodes.Callvirt, snapshots.Methods.Single(m => m.Name == "TryReadTileData"));
        il.Emit(OpCodes.Ret);
        il.Append(fallback);
        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Callvirt, get);
        il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Cgt_Un); il.Emit(OpCodes.Ret);
        return method;
    }

    private static bool IsSpecializedByWorldCodec(string name) => name is
        "clearWorld" or "LoadWorldTiles" or "SaveWorldTiles" or "ClearTempTiles" or "ScanTiles" or
        "QuickWater" or "WaterCheck" or "ConvertOldTileEntities";
}
