using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace TerrariaRuntime.Patcher;

[MonoMod.MonoModIgnore]
internal static class NativeTileAudit
{
    internal static void Write(string path)
    {
        using var module = ModuleDefinition.ReadModule(path);
        static bool ContainsTile(TypeReference t) => t.FullName is "Terraria.Tile" or "Terraria.ITile" ||
            t is GenericInstanceType g && g.GenericArguments.Any(ContainsTile) ||
            t is TypeSpecification s && ContainsTile(s.ElementType);
        var types = module.GetTypes().ToArray();
        var fields = types.SelectMany(t => t.Fields).Where(f => ContainsTile(f.FieldType)).Select(f => f.FullName).ToArray();
        var signatures = types.SelectMany(t => t.Methods)
            .Where(m => ContainsTile(m.ReturnType) || m.Parameters.Any(p => ContainsTile(p.ParameterType))).Count();
        int methods = 0, gridReads = 0, gridWrites = 0, providerReads = 0, providerWrites = 0, providerPresence = 0;
        foreach (var method in types.SelectMany(t => t.Methods).Where(m => m.HasBody))
        {
            bool touchesTile = false;
            foreach (var i in method.Body.Instructions)
            {
                if (i.Operand is not MethodReference call) continue;
                touchesTile |= ContainsTile(call.DeclaringType) || ContainsTile(call.ReturnType) ||
                    call.Parameters.Any(p => ContainsTile(p.ParameterType));
                if (call.DeclaringType.FullName == "TerrariaRuntime.NativeTileReads")
                {
                    if (call.Name == "HasTile") providerPresence++;
                    else if (call.Name.StartsWith("Write_", StringComparison.Ordinal)) providerWrites++;
                    else providerReads++;
                }
                if (call.DeclaringType.FullName != "TerrariaRuntime.ICollection`1<Terraria.ITile>" &&
                    !(call.DeclaringType is ArrayType array && ContainsTile(array.ElementType))) continue;
                if (call.Name is "get_Item" or "Get") gridReads++;
                if (call.Name is "set_Item" or "Set") gridWrites++;
            }
            if (touchesTile) methods++;
        }
        Console.WriteLine(JsonSerializer.Serialize(new { module = module.Name, methods, signatures, fields, gridReads, gridWrites, providerReads, providerWrites, providerPresence },
            new JsonSerializerOptions { WriteIndented = true }));
    }
}
