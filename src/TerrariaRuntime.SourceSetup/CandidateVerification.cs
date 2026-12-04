using Mono.Cecil;
using System.Security.Cryptography;

namespace TerrariaRuntime.SourceSetup;

internal static class CandidateVerification
{
    public static bool Check(SourceWorkspace workspace, bool verifyLifecycleHooks = false, bool verifyHostHooks = false,
        bool verifyProviderPilot = false, bool verifyVegaHooks = false, bool verifyContinuations = false, bool verifySoa = false,
        bool verifyHosted = false)
    {
        ServerDecompilation.VerifyInput(workspace.Input);
        using var original = ModuleDefinition.ReadModule(workspace.Input);
        using var candidate = ModuleDefinition.ReadModule(workspace.CandidateAssembly);

        var sourceResources = Resources(original);
        var candidateResources = Resources(candidate);
        if (workspace.CandidateTargetFramework == "net11.0")
        {
            // The legacy embedded serializer is replaced by an explicit modern
            // package in this one opt-in build target. All game resources and
            // remaining vendor resource bytes must still match the pinned input.
            if (!sourceResources.Remove(Net11Candidate.LegacyJsonResource) ||
                candidateResources.ContainsKey(Net11Candidate.LegacyJsonResource) ||
                !candidate.Assembly.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.Versioning.TargetFrameworkAttribute" &&
                    a.ConstructorArguments.Count == 1 &&
                    a.ConstructorArguments[0].Value as string == ".NETCoreApp,Version=v11.0"))
            {
                Console.WriteLine("CoreCLR target or approved Newtonsoft.Json resource replacement is invalid.");
                return false;
            }
            Console.WriteLine("Verified net11.0 target and approved Newtonsoft.Json resource replacement.");
        }
        if (verifySoa)
        {
            if ((candidate.GetType("TerrariaRuntime.EmbeddedWorldHost") != null) != verifyHosted)
            {
                Console.WriteLine("The hosted experiment must be built and verified with the explicit hosted profile, never the release profile.");
                return false;
            }
            if (!sourceResources.Remove(IntegratedReLogic.ResourceName) || candidateResources.ContainsKey(IntegratedReLogic.ResourceName) ||
                candidate.AssemblyReferences.Any(x => x.Name is "ReLogic" or "System.Windows.Forms" or "FNA") ||
                candidate.GetType("ReLogic.OS.Platform") == null || candidate.GetType("ReLogic.Threading.FastParallel") == null ||
                candidate.GetType("Microsoft.Xna.Framework.Vector2") is not { IsValueType: true } ||
                candidate.GetType("Microsoft.Xna.Framework.Color") is not { IsValueType: true })
            {
                Console.WriteLine("Source SoA candidate must own ReLogic/XNA without external or embedded desktop DLLs.");
                return false;
            }
            Console.WriteLine("Verified integrated ReLogic/XNA and absence of external desktop references.");
        }
        var mismatches = sourceResources.Where(pair => !candidateResources.TryGetValue(pair.Key, out string? hash) || hash != pair.Value)
            .Select(pair => pair.Key).ToArray();
        var sourceApi = PublicSurface(original);
        var candidateApi = PublicSurface(candidate);
        var missing = sourceApi.Except(candidateApi).ToHashSet(StringComparer.Ordinal);
        int approved = 0;
        // The existing production patch makes statusText a property so that
        // changes can be observed. Allow only that exact field replacement,
        // with a public static string getter and setter and a source hook.
        var status = candidate.GetType("Terraria.Main")?.Properties.SingleOrDefault(p => p.Name == "statusText");
        if (status?.PropertyType.FullName == "System.String" &&
            status.GetMethod is { IsPublic: true, IsStatic: true } &&
            status.SetMethod is { IsPublic: true, IsStatic: true, HasBody: true } &&
            status.SetMethod.Body.Instructions.Any(i => i.Operand is MethodReference m &&
                m.DeclaringType.FullName == "HookEvents.Terraria.Main" && m.Name.Contains("set_statusText", StringComparison.OrdinalIgnoreCase)))
        {
            if (missing.Remove("field System.String Terraria.Main::statusText")) approved++;
        }
        bool providerValid = (!verifyProviderPilot || VerifyProviderPilot(candidate)) &&
            (!verifySoa || (VerifySoa(candidate) && VerifyExplicitWorldCollision(candidate) && VerifyScopedWorldSources(candidate) &&
                VerifyDedicatedJitWarmup(candidate) && VerifyClientCombatText(candidate)));
        if (verifyProviderPilot && providerValid)
        {
            if (missing.Remove("field Terraria.Tile[0...,0...] Terraria.Main::tile")) approved++;
            if (missing.Remove("method Terraria.Tile[0...,0...] Terraria.WorldBuilding.GenBase::get__tiles()")) approved++;
        }
        if (verifySoa && providerValid)
        {
            foreach (var (name, type) in TileFields)
                if (missing.Remove($"field {type} Terraria.Tile::{name}")) approved++;
            if (missing.Remove("field Terraria.Tile[0...,0...] Terraria.Main::tile")) approved++;
            if (missing.Remove("method Terraria.Tile[0...,0...] Terraria.WorldBuilding.GenBase::get__tiles()")) approved++;
            if (missing.Remove("method System.Object Terraria.Tile::Clone()")) approved++;
        }
        Console.WriteLine($"Embedded resources: {sourceResources.Count} original, {candidateResources.Count} candidate; missing/changed: {mismatches.Length}.");
        Console.WriteLine($"Public API: {sourceApi.Count} original, {candidateApi.Count} candidate; approved source changes: {approved}; missing: {missing.Count}.");
        foreach (string mismatch in mismatches.Take(20)) Console.WriteLine("resource: " + mismatch);
        foreach (string mismatch in missing.OrderBy(x => x, StringComparer.Ordinal).Take(verifySoa ? int.MaxValue : 20)) Console.WriteLine("API: " + mismatch);
        return mismatches.Length == 0 && sourceResources.Count == candidateResources.Count &&
            missing.Count == 0 && providerValid && (!verifyLifecycleHooks || VerifyLifecycleHooks(candidate)) &&
            (!verifyHostHooks || VerifyHostHooks(candidate, workspace.CandidateTargetFramework == "net11.0")) &&
            (!verifyVegaHooks || VerifyVegaGeneratedHooks(candidate)) &&
            (!verifyContinuations || VerifyVegaContinuationHooks(candidate));
    }

    private static readonly (string Name, string Type)[] TileFields =
    [
        ("type", "System.UInt16"), ("wall", "System.UInt16"), ("liquid", "System.Byte"),
        ("sTileHeader", "System.UInt16"), ("bTileHeader", "System.Byte"),
        ("bTileHeader2", "System.Byte"), ("bTileHeader3", "System.Byte"),
        ("frameX", "System.Int16"), ("frameY", "System.Int16")
    ];

    private static bool VerifyExplicitWorldCollision(ModuleDefinition module)
    {
        var collision = module.GetType("Terraria.Collision");
        if (collision is null) return false;
        foreach (string name in new[] { "SolidCollision", "LavaCollision", "WetCollision", "TileCollision", "CanHit" })
        {
            var overload = collision.Methods.SingleOrDefault(m => m.Name == name && m.IsPublic &&
                m.Parameters.Count > 0 && m.Parameters[0].ParameterType.FullName == "Terraria.TileMap");
            var core = collision.Methods.SingleOrDefault(m => m.Name == name + "Core" && m.HasBody);
            if (overload is null || core is null || core.Body.Instructions.Any(i =>
                i.Operand is MemberReference member &&
                (member.DeclaringType?.FullName == "Terraria.Main" ||
                    (member is FieldReference && member.DeclaringType?.FullName == "Terraria.Collision"))))
            {
                Console.WriteLine("Invalid explicit world collision boundary: " + name);
                return false;
            }
        }
        Console.WriteLine("Explicit world collision boundaries: PASS");
        return true;
    }

    private static bool VerifyScopedWorldSources(ModuleDefinition module)
    {
        (string Type, string Method)[] methods =
        [
            ("Terraria.NetMessage", "CompressTileBlockCore"),
            ("Terraria.WorldSectionSource", "FindChest"),
            ("Terraria.WorldSectionSource", "ReadSign"),
            ("Terraria.WorldSectionSource", "FindEntity"),
            ("Terraria.Sign", "ReadSignCore"),
            ("Terraria.Sign", "KillSignCore"),
            ("Terraria.NPC", "TargetClosestCore"),
            ("Terraria.NPC", "TryTrackingTarget"),
            ("Terraria.NPC", "SetTargetTrackingValues"),
            ("Terraria.Projectile", "FindTargetWithLineOfSightCore"),
            ("Terraria.WorldTargetSource", "CanHit"),
            ("Terraria.WorldItem", "FindOwnerCandidateCore")
        ];
        foreach (var (type, name) in methods)
        {
            var method = module.GetType(type)?.Methods.SingleOrDefault(m => m.Name == name && m.HasBody);
            if (method is null || method.Body.Instructions.Any(i => i.Operand is MemberReference member &&
                (member.DeclaringType?.FullName == "Terraria.Main" ||
                    (member is FieldReference && member.DeclaringType?.FullName == "Terraria.NetMessage" &&
                        member.Name.StartsWith("_compress", StringComparison.Ordinal)))))
            {
                Console.WriteLine("Invalid scoped native world boundary: " + type + "::" + name);
                return false;
            }
        }
        Console.WriteLine("Scoped world sections and entity targets: PASS");
        return true;
    }

    private static bool VerifyClientCombatText(ModuleDefinition module)
    {
        var buffer = module.GetType("Terraria.MessageBuffer");
        var calls = buffer?.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Select(i => i.Operand).OfType<MethodReference>().Count(m =>
                m.DeclaringType.FullName == "TerrariaRuntime.ClientCombatText" && m.Name == "Sanitize");
        bool success = calls == 2;
        Console.WriteLine($"Client combat text sanitization: {(success ? "PASS" : "FAIL")}");
        return success;
    }

    private static bool VerifyDedicatedJitWarmup(ModuleDefinition module)
    {
        var warmup = module.GetType("TerrariaRuntime.DedicatedJitWarmup");
        var loop = module.GetType("Terraria.Main")?.Methods.SingleOrDefault(m => m.Name == "DedServ");
        var named = warmup?.Methods.SingleOrDefault(m => m.Name == "PrepareNamed" && m.HasBody);
        var calls = loop?.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().ToArray() ?? [];
        int prepare = Array.FindIndex(calls, m => m.DeclaringType.FullName == warmup?.FullName && m.Name == "Prepare");
        int listen = Array.FindIndex(calls, m => m.DeclaringType.FullName == "Terraria.Netplay" && m.Name == "StartServer");
        bool success = prepare >= 0 && listen > prepare &&
            named?.Body.Instructions.Any(i => i.Operand is MethodReference m &&
                m.DeclaringType.FullName == "System.Runtime.CompilerServices.RuntimeHelpers" && m.Name == "PrepareMethod") == true;
        Console.WriteLine($"Dedicated pre-admission JIT preparation: {(success ? "PASS" : "FAIL")}");
        return success;
    }

    private static bool VerifySoa(ModuleDefinition module)
    {
        var tile = module.GetType("Terraria.Tile");
        var storage = module.GetType("Terraria.TileMap");
        var detached = module.GetType("Terraria.TileData");
        bool success = tile is { IsPublic: true, IsValueType: true } &&
            tile.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.IsReadOnlyAttribute") &&
            tile.Fields.Where(f => !f.IsStatic).Select(f => f.FieldType.FullName).OrderBy(n => n)
                .SequenceEqual(new[] { "System.Int32", "Terraria.TileMap" }) &&
            tile.Interfaces.Count == 0 &&
            TileFields.All(f => tile.Properties.Any(p => p.Name == f.Name &&
                p.PropertyType.FullName == f.Type + "&" && p.GetMethod is { IsPublic: true })) &&
            storage is { IsPublic: true, IsClass: true } &&
            storage.Properties.Any(p => p.Name == "Item" && p.PropertyType.FullName == "Terraria.Tile" && p.SetMethod is null) &&
            detached is { IsPublic: true, IsValueType: true, PackingSize: 1 } &&
            module.GetType("Terraria.Main")?.Properties.Any(p => p.Name == "tile" && p.PropertyType.FullName == "Terraria.TileMap" &&
                p.GetMethod is { IsPublic: true, IsStatic: true } && p.SetMethod is { IsPrivate: true, IsStatic: true }) == true &&
            module.GetType("Terraria.WorldBuilding.GenBase")?.Methods.Any(m => m.Name == "get__tiles" &&
                m.ReturnType.FullName == "Terraria.TileMap") == true;
        Console.WriteLine($"Source native SoA layout: {(success ? "PASS" : "FAIL")}");
        return success;
    }

    private static bool VerifyProviderPilot(ModuleDefinition module)
    {
        const string grid = "TerrariaRuntime.ICollection`1<Terraria.Tile>";
        var main = module.GetType("Terraria.Main");
        var gen = module.GetType("Terraria.WorldBuilding.GenBase");
        var field = main?.Fields.SingleOrDefault(f => f.Name == "tile");
        var getter = gen?.Methods.SingleOrDefault(m => m.Name == "get__tiles");
        bool success = field is { IsPublic: true, IsStatic: true, IsInitOnly: true } && field.FieldType.FullName == grid &&
            getter is { IsFamily: true, IsStatic: true } && getter.ReturnType.FullName == grid &&
            module.GetType("TerrariaRuntime.ICollection`1") is { IsInterface: true } &&
            module.GetType("TerrariaRuntime.DefaultCollection`1") is { IsPublic: true };
        Console.WriteLine($"Source native provider pilot: {(success ? "PASS" : "FAIL")}");
        return success;
    }

    private static bool VerifyVegaGeneratedHooks(ModuleDefinition module)
    {
        // Deliberately qualify the actual generated-hook dependency set of
        // current Vega, not every method exported by the legacy generator.
        (string Type, string[] Methods)[] groups =
        [
            ("Main", ["Update", "DoUpdate_AutoSave", "ReadLineInput", "startDedInput", "set_statusText", "get_worldPathName"]),
            ("Netplay", ["UpdateServerInMainThread"]),
            ("IO.WorldFile", ["LoadWorld", "LoadWorld_Version2", "LoadWorldTiles", "LoadChests",
                "LoadSigns", "LoadNPCs", "LoadTileEntities", "InternalSaveWorld"]),
            ("WorldGen", ["GenerateWorld", "nextCount", "StartHardmode", "TileFrame", "KillTile", "WaterCheck"]),
            ("NPC", ["NewNPC", "GetActivePlayerCount", "AI"]),
            ("Projectile", ["Damage_TryUsingPowders"])
        ];
        int expected = 0, present = 0;
        foreach (var group in groups)
        {
            var native = module.GetType("Terraria." + group.Type);
            var hooks = module.GetType("HookEvents.Terraria." + group.Type);
            foreach (string name in group.Methods)
            {
                expected++;
                if (hooks?.Events.Any(e => e.Name == name) == true &&
                    native?.Methods.Any(m => m.Name == name && m.HasBody && m.Body.Instructions.Any(i =>
                        i.Operand is MethodReference target && target.DeclaringType.FullName == hooks.FullName &&
                        target.Name == $"Invoke{name}WithSubscribers")) == true)
                {
                    present++;
                }
                else
                {
                    Console.WriteLine($"Missing generated native hook: {group.Type}.{name}");
                }
            }
        }
        Console.WriteLine($"Vega direct generated hooks: {present}/{expected}.");
        return present == expected;
    }

    private static bool VerifyVegaContinuationHooks(ModuleDefinition module)
    {
        (string Type, string[] Methods)[] groups =
        [
            ("MessageBuffer", ["GetData"]),
            ("WorldGen", ["Check3x2"]),
            ("Wiring", ["TripWire"]),
            ("NPC", ["NewNPCInstanceInSlot"]),
            ("Projectile", ["NewProjectileSetup", "Kill_ExplodeTiles", "Damage_PVP"]),
            ("Player", ["Hurt", "ItemCheck_MeleeHitPVP", "KillMe"]),
            ("GameContent.Bestiary.NPCKillsTracker", ["RegisterKill"])
        ];
        int expected = 0, present = 0;
        foreach (var group in groups)
        {
            var native = module.GetType("Terraria." + group.Type);
            var hooks = module.GetType("On.Terraria." + group.Type);
            foreach (string name in group.Methods)
            {
                expected++;
                if (hooks?.Events.Any(e => e.Name == name) == true &&
                    native?.Methods.Any(m => m.Name == name && m.HasBody && m.Body.Instructions.Any(i =>
                        i.Operand is MethodReference target && target.DeclaringType.FullName == hooks.FullName &&
                        target.Name == $"Get{name}Continuation")) == true &&
                    native.Methods.Any(m => m.Name == "terraria_runtime_on_" + name && m.HasBody))
                    present++;
                else
                    Console.WriteLine($"Missing native continuation: {group.Type}.{name}");
            }
        }
        bool readiness = module.GetType("Terraria.RemoteClient")?.Methods.Any(m => m.Name == "Update" && m.HasBody &&
            m.Body.Instructions.Any(i => i.Operand is MethodReference target &&
                target.DeclaringType.FullName == "TerrariaRuntime.Hooks/Netplay" &&
                target.Name == "CanStartServerReceive")) == true;
        Console.WriteLine($"Vega direct source continuations: {present}/{expected}; receive readiness: {(readiness ? "PASS" : "FAIL")}.");
        return present == expected && readiness;
    }

    // Reporting only: a matching signature does not establish behavioral or
    // binary parity, and generated hook namespaces still require migration.
    public static void CompareHooks(SourceWorkspace workspace, string patchedRuntime)
    {
        using var baseline = ModuleDefinition.ReadModule(patchedRuntime);
        using var candidate = ModuleDefinition.ReadModule(workspace.CandidateAssembly);
        foreach (string ns in new[] { "TerrariaRuntime", "HookEvents", "On", "IL" })
        {
            var expected = NamespaceSurface(baseline, ns);
            var actual = NamespaceSurface(candidate, ns);
            var missing = expected.Except(actual).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            Console.WriteLine($"{ns}: {expected.Count - missing.Length}/{expected.Count} baseline signatures present.");
            foreach (string entry in missing)
                Console.WriteLine("missing: " + entry);
        }
    }

    private static HashSet<string> NamespaceSurface(ModuleDefinition module, string ns) =>
        module.Types.Where(t => t.IsPublic && (t.Namespace == ns || t.Namespace.StartsWith(ns + ".", StringComparison.Ordinal)))
            .SelectMany(Surface).ToHashSet(StringComparer.Ordinal);

    private static bool VerifyHostHooks(ModuleDefinition module, bool net11)
    {
        // Check native call sites, not merely declarations of public hooks.
        (string Type, string Method, string Hook, string Callback)[] required =
        [
            ("Netplay", "InitializeServer", "Netplay", "InvokeCreateServerTcpListener"),
            ("Netplay", "UpdateServerInMainThread", "Netplay", "TryInvokeServerPacketPass"),
            ("Netplay", "OnConnectionAccepted", "Netplay", "EnqueueServerConnection"),
            ("RemoteClient", "Activate", "Netplay", "NotifyServerConnectionActivated"),
            ("RemoteClient", "Reset", "Netplay", "NotifyServerConnectionClosing"),
            ("RemoteClient", "Reset", "Netplay", "NotifyServerConnectionClosed"),
            ("MessageBuffer", "GetData", "Netplay", "NotifyServerPlayerBeforeWorldData"),
            ("MessageBuffer", "GetData", "Netplay", "NotifyServerPlayerEnteringWorld"),
            ("MessageBuffer", "GetData", "MessageBuffer", "InvokeClientUUIDReceived"),
            ("MessageBuffer", "GetData", "MessageBuffer", "InvokeGetData"),
            ("NetMessage", "CheckBytes", "NetMessage", "GetServerFrameBudget"),
            ("NetMessage", "CheckBytes", "NetMessage", "StopAfterServerFrame"),
            ("NetMessage", "CompressTileBlock", "NetMessage", "TryWriteServerTileBlock"),
            ("MessageBuffer", "GetData", "MessageBuffer", "ResolveServerNpcHit"),
            ("MessageBuffer", "GetData", "MessageBuffer", "NotifyServerProjectileSync"),
            ("NetMessage", net11 ? "terraria_runtime_hook_SendData" : "SendData", "NetMessage", "InvokeSendData"),
            ("NetMessage", "SyncConnectedPlayer", "NetMessage", "InvokePlayerAnnounce"),
            ("NetMessage", "SyncDisconnectedPlayer", "NetMessage", "InvokePlayerAnnounce"),
            ("IO.WorldFile", "InternalSaveWorld", "Main", "NotifyDedicatedWorldSaveCompleted"),
            ("IO.WorldFile", "SaveWorld", "Main", "NotifyDedicatedWorldSaveFailure"),
            ("Main", "startDedInputCallBack", "Main", "InvokeCommandProcess")
        ];
        if (net11)
        {
            // The generated send wrapper preserves owned-buffer semantics when
            // observed; without subscribers, the native path may borrow.
            required =
            [
                .. required,
                ("NetMessage", "orig_SendData", "NetMessage", "InvokeCreatePacketWriter"),
                ("NetMessage", "SendPacket", "NetMessage", "EnsureOwnedPacketBeforeHook")
            ];
        }
        bool success = true;
        foreach (var entry in required)
        {
            int count = module.GetType("Terraria." + entry.Type)?.Methods
                .Where(m => (m.Name == entry.Method || m.Name == "terraria_runtime_hook_" + entry.Method ||
                    m.Name == "terraria_runtime_on_" + entry.Method) && m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Count(i => i.Operand is MethodReference m &&
                    m.DeclaringType.FullName == "TerrariaRuntime.Hooks/" + entry.Hook &&
                    m.Name == entry.Callback) ?? 0;
            int expected = entry.Callback == "InvokeSendData" ? 2 : 1;
            if (count == expected)
                continue;
            success = false;
            Console.WriteLine($"Expected {expected} {entry.Type}.{entry.Method} -> {entry.Callback} call(s), found {count}.");
        }
        var client = module.GetType("Terraria.RemoteClient");
        success &= client is not null && client.Properties.Any(p => p.Name == "Data" && p.GetMethod.IsPublic && p.SetMethod.IsPublic)
            && client.Properties.Any(p => p.Name == "ClientUUID" && p.GetMethod.IsPublic && p.SetMethod.IsPublic);
        Console.WriteLine($"Source host hooks: {(success ? "PASS" : "FAIL")}");
        return success;
    }

    private static bool VerifyLifecycleHooks(ModuleDefinition module)
    {
        const string hookName = "TerrariaRuntime.Hooks/Main";
        var hook = module.GetType("TerrariaRuntime.Hooks")?.NestedTypes.SingleOrDefault(x => x.Name == "Main");
        var dedicatedLoop = module.GetType("Terraria.Main")?.Methods.SingleOrDefault(x => x.Name == "DedServ");
        if (hook is null || dedicatedLoop is null)
            return false;

        string[] events = ["DedicatedWorldReady", "DedicatedTickCompleted", "DedicatedWorldStopping"];
        var calls = dedicatedLoop.Body.Instructions.Where(i => i.Operand is MethodReference m &&
            m.DeclaringType.FullName == hookName).Select(i => ((MethodReference)i.Operand).Name).ToArray();
        bool success = events.All(name => hook.Events.Any(e => e.Name == name)) &&
            calls.SequenceEqual(events.Select(name => "Notify" + name));
        Console.WriteLine($"Source lifecycle hooks: {(success ? "PASS" : "FAIL")}");
        return success;
    }

    private static Dictionary<string, string> Resources(ModuleDefinition module) =>
        module.Resources.OfType<EmbeddedResource>().ToDictionary(x => x.Name, x =>
        {
            using var stream = x.GetResourceStream();
            return Convert.ToHexString(SHA256.HashData(stream));
        }, StringComparer.Ordinal);

    private static HashSet<string> PublicSurface(ModuleDefinition module) => module.Types.Where(t => t.IsPublic)
        .SelectMany(Surface).ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<string> Surface(TypeDefinition type)
    {
        yield return "type " + type.FullName;
        foreach (var method in type.Methods.Where(x => x.IsPublic || x.IsFamily || x.IsFamilyOrAssembly))
            yield return "method " + method.FullName;
        foreach (var field in type.Fields.Where(x => x.IsPublic || x.IsFamily || x.IsFamilyOrAssembly))
            yield return "field " + field.FullName;
        foreach (var nested in type.NestedTypes.Where(x => x.IsNestedPublic || x.IsNestedFamily || x.IsNestedFamilyOrAssembly))
            foreach (string entry in Surface(nested)) yield return entry;
    }
}
