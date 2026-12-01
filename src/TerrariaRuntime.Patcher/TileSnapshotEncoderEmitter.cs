using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using MonoMod.Utils;

namespace TerrariaRuntime.Patcher;

// The wire and WLD formats are still written by Terraria. Only the representation of a tile read changes.
[MonoMod.MonoModIgnore]
internal static class TileSnapshotEncoderEmitter
{
    internal static void Apply(ModuleDefinition module)
    {
        var data = module.GetType("Terraria.TileData");
        var source = module.GetType("Terraria.ITileDataSnapshots");
        var same = module.GetType("Terraria.Tile").Methods.Single(m => m.Name == "isTheSameAs").Clone();
        same.DeclaringType = null;
        same.Name = "SameForEncoding";
        same.Attributes = MethodAttributes.Public | MethodAttributes.HideBySig;
        same.Parameters[0].ParameterType = new ByReferenceType(data);
        same.Overrides.Clear();
        data.Methods.Add(same);
        ConvertCalls(same, data, same);

        foreach (var (type, name) in new[] { ("Terraria.NetMessage", "CompressTileBlock_Inner"), ("Terraria.IO.WorldFile", "SaveWorldTiles") })
        {
            var original = module.GetType(type).Methods.Single(m => m.Name == name);
            var method = original.Clone();
            method.Name += "Values";
            method.DeclaringType = null;
            method.Attributes = MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig;
            original.DeclaringType.Methods.Add(method);
            var provider = new ParameterDefinition("storage", ParameterAttributes.None, source);
            method.Parameters.Add(provider);
            var body = method.Body;
            body.SimplifyMacros();
            var il = body.GetILProcessor();
            var locals = body.Variables.Where(v => v.VariableType.FullName == "Terraria.ITile").ToArray();
            foreach (var v in locals) v.VariableType = new ByReferenceType(data);
            var instructions = body.Instructions.ToArray();
            int lookups = 0;
            foreach (var i in instructions)
            {
                if (i.Operand is FieldReference { Name: "tile", DeclaringType.FullName: "Terraria.Main" })
                {
                    i.OpCode = OpCodes.Ldarg;
                    i.Operand = provider;
                }
                else if (i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference { Name: "get_Item" } get &&
                    get.DeclaringType.FullName == "TerrariaRuntime.ICollection`1<Terraria.ITile>")
                {
                    // Every syntactic lookup owns its scratch. A missing look-ahead is legal in WLD RLE.
                    bool required = i.Next.OpCode == OpCodes.Stloc;
                    var snapshot = new VariableDefinition(data);
                    body.Variables.Add(snapshot);
                    i.OpCode = OpCodes.Ldloca;
                    i.Operand = snapshot;
                    var cursor = i;
                    void After(Instruction op) { il.InsertAfter(cursor, op); cursor = op; }
                    After(il.Create(OpCodes.Callvirt, source.Methods.Single(m => m.Name == "TryReadTileData")));
                    var success = il.Create(OpCodes.Ldloca, snapshot);
                    After(il.Create(OpCodes.Brtrue, success));
                    if (required)
                    {
                        // The CLR throws NullReferenceException for throw null, as for the original callvirt.
                        After(il.Create(OpCodes.Ldnull));
                        After(il.Create(OpCodes.Throw));
                    }
                    else
                    {
                        After(il.Create(OpCodes.Ldc_I4_0)); After(il.Create(OpCodes.Conv_U));
                        var join = il.Create(OpCodes.Nop);
                        After(il.Create(OpCodes.Br, join)); After(success); After(join);
                    }
                    if (required) After(success);
                    lookups++;
                }
                else if (i.OpCode == OpCodes.Ldnull && i.Next.OpCode == OpCodes.Stloc && locals.Contains(i.Next.Operand))
                {
                    i.OpCode = OpCodes.Ldc_I4_0;
                    il.InsertAfter(i, il.Create(OpCodes.Conv_U));
                }
                else if (i.OpCode == OpCodes.Ldloc && locals.Contains(i.Operand) &&
                    i.Next.OpCode == OpCodes.Stloc && locals.Contains(i.Next.Operand))
                {
                    // The section encoder retains the prior tile while the next read reuses its scratch.
                    var previous = new VariableDefinition(data);
                    body.Variables.Add(previous);
                    var load = il.Create(OpCodes.Ldobj, data);
                    var store = il.Create(OpCodes.Stloc, previous);
                    il.InsertAfter(i, load); il.InsertAfter(load, store); il.InsertAfter(store, il.Create(OpCodes.Ldloca, previous));
                }
            }
            if (lookups != (name == "SaveWorldTiles" ? 2 : 1)) throw new InvalidOperationException($"Unexpected grid lookups in {name}.");
            ConvertCalls(method, data, same);
            body.OptimizeMacros();
            TileRunDecoderEmitter.Dispatch(original, method, source, "get_CanEncodeTileValues");
        }
    }

    private static void ConvertCalls(MethodDefinition method, TypeDefinition data, MethodDefinition same)
    {
        foreach (var i in method.Body.Instructions)
        {
            if (i.Operand is not MethodReference call || call.DeclaringType.FullName is not ("Terraria.Tile" or "Terraria.ITile")) continue;
            if (call.Name.StartsWith("get_", StringComparison.Ordinal))
            {
                i.OpCode = OpCodes.Ldfld;
                i.Operand = data.Fields.Single(f => string.Equals(f.Name, call.Name.Substring(4), StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                i.OpCode = OpCodes.Call;
                i.Operand = call.Name == "isTheSameAs" ? same : data.Methods.Single(m => m.Name == call.Name &&
                    m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(call.Parameters.Select(p => p.ParameterType.FullName)));
            }
        }
    }
}
