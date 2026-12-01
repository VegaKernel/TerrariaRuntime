using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Utils;

namespace TerrariaRuntime.Patcher;

/// <summary>Move the native payload as one value while retaining the reference ABI for unconverted callers.</summary>
[MonoMod.MonoModIgnore]
internal static class NativeTileDataEmitter
{
    internal static void Apply(ModuleDefinition module, int stride)
    {
        var tile = module.GetType("Terraria.Tile");
        var data = module.GetType("Terraria.TileData") ?? throw new TypeLoadException("Terraria.TileData");
        data.ClassSize = stride;
        var state = new FieldDefinition("_data", FieldAttributes.Private, data);
        var previous = tile.Fields.Where(f => !f.IsStatic).ToArray();
        if (previous.Length != data.Fields.Count)
            throw new InvalidOperationException("Unexpected native tile fields.");
        foreach (var field in data.Fields)
        {
            string name = char.ToLowerInvariant(field.Name[0]) + field.Name.Substring(1);
            var property = tile.Properties.Single(p => p.Name == name);
            var backing = previous.Single(f => f.Name == $"<{name}>k__BackingField");
            if (field.FieldType.FullName != backing.FieldType.FullName)
                throw new InvalidOperationException($"Unexpected tile field type for {name}.");
            foreach (var accessor in new[] { property.GetMethod, property.SetMethod })
            {
                var instructions = accessor.Body.Instructions;
                var access = instructions.Single(i => i.Operand is FieldReference f && f.FullName == backing.FullName);
                if (instructions[0].OpCode != OpCodes.Ldarg_0 ||
                    access.OpCode != (accessor.IsGetter ? OpCodes.Ldfld : OpCodes.Stfld))
                    throw new InvalidOperationException($"Unexpected tile accessor {accessor.FullName}.");
                accessor.Body.GetILProcessor().InsertAfter(instructions[0], Instruction.Create(OpCodes.Ldflda, state));
                access.Operand = field;
            }
        }
        // A changed engine must fail patching if an access would survive removal of its field.
        var oldFields = previous.Select(f => f.FullName).ToHashSet(StringComparer.Ordinal);
        foreach (var type in module.GetTypes())
            foreach (var method in type.Methods)
                if (method.HasBody && method.Body.Instructions.Any(i => i.Operand is FieldReference f && oldFields.Contains(f.FullName)))
                    throw new InvalidOperationException($"Unconverted tile field access in {method.FullName}.");
        foreach (var field in previous) tile.Fields.Remove(field);
        tile.Fields.Add(state);
        // Reuse the target compiler's modreq and attribute assembly, not the patcher's core library.
        var readOnly = module.GetType("Terraria.ITileDataRuns").Methods.Single(m => m.Name == "WriteTileRun").Parameters.Last();
        var borrow = new MethodDefinition("ReadNativeData", MethodAttributes.Public | MethodAttributes.HideBySig, readOnly.ParameterType);
        borrow.MethodReturnType.CustomAttributes.Add(new CustomAttribute(
            readOnly.CustomAttributes.Single(a => a.AttributeType.Name == "IsReadOnlyAttribute").Constructor));
        tile.Methods.Add(borrow);
        var reader = borrow.Body.GetILProcessor();
        reader.Emit(OpCodes.Ldarg_0);
        reader.Emit(OpCodes.Ldflda, state);
        reader.Emit(OpCodes.Ret);
        AddScalarOperations(tile, data);
    }

    private static void AddScalarOperations(TypeDefinition tile, TypeDefinition data)
    {
        // Only copy closed scalar operations. No heap references or mutable locals can escape.
        var byName = data.Fields.ToDictionary(f => char.ToLowerInvariant(f.Name[0]) + f.Name.Substring(1));
        foreach (var original in tile.Methods)
        {
            if (!original.HasBody || original.IsStatic || original.IsSpecialName ||
                original.ReturnType.IsByReference || original.Body.ExceptionHandlers.Count != 0 ||
                original.Parameters.Any(p => !p.ParameterType.IsPrimitive) ||
                !(original.ReturnType.IsPrimitive || original.ReturnType.MetadataType == MetadataType.Void)) continue;
            var instructions = original.Body.Instructions;
            bool IsProperty(MethodReference call) =>
                (call.DeclaringType.FullName == "Terraria.Tile" || call.DeclaringType.FullName == "Terraria.ITile") &&
                (call.Name.StartsWith("get_", StringComparison.Ordinal) || call.Name.StartsWith("set_", StringComparison.Ordinal)) &&
                byName.ContainsKey(call.Name.Substring(4));
            if (!instructions.Any(i => i.Operand is MethodReference) ||
                instructions.Any(i => i.Operand is MethodReference call && !IsProperty(call) ||
                    i.OpCode.Code is Code.Box or Code.Newarr or Code.Newobj)) continue;
            var valueMethod = original.Clone();
            valueMethod.DeclaringType = null;
            valueMethod.Attributes = MethodAttributes.Public | MethodAttributes.HideBySig;
            valueMethod.Overrides.Clear();
            data.Methods.Add(valueMethod);
            foreach (var i in valueMethod.Body.Instructions)
            {
                if (i.Operand is not MethodReference call) continue;
                i.OpCode = call.Name.StartsWith("get_", StringComparison.Ordinal) ? OpCodes.Ldfld : OpCodes.Stfld;
                i.Operand = byName[call.Name.Substring(4)];
            }
        }
    }
}
