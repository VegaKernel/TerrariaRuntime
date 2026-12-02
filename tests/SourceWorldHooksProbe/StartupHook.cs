using System.Text;
using Generated = HookEvents.Terraria.IO.WorldFile;
using Native = Terraria.IO.WorldFile;
using Hooks = TerrariaRuntime.Hooks;

// Runs in a normal dedicated server process before any world load. The real
// fixture is a disposable WLD; no application hook is stubbed.
public static class StartupHook
{
    private static readonly List<(string Section, TrackingReader Reader)> substitutions = [];

    public static void Initialize()
    {
        Generated.LoadWorld += (_, e) =>
        {
            Require(e.ContinueExecution, "LoadWorld default continuation");
            Trace("load-world-before");
            e.ContinueExecution = false;
            e.OriginalMethod();
            Trace("load-world-after");
        };
        Generated.LoadWorld_Version2 += Version2;
        Generated.LoadWorldTiles += Tiles;
        Generated.LoadChests += (sender, e) =>
        {
            Require(sender is null && e.ContinueExecution, "chests static sender");
            Trace("chests-before");
            e.ContinueExecution = false;
            e.OriginalMethod(e.reader);
            Trace("chests-after");
        };
        Generated.LoadSigns += (sender, e) =>
        {
            Require(sender is null && e.ContinueExecution, "signs static sender");
            e.reader = Substitute("signs", e.reader);
        };
        Generated.LoadNPCs += (sender, e) =>
        {
            Require(sender is null && e.ContinueExecution, "NPCs static sender");
            Trace("npcs-before");
            e.ContinueExecution = false;
            e.OriginalMethod(e.reader);
            Trace("npcs-after");
        };
        Generated.LoadTileEntities += (sender, e) =>
        {
            Require(sender is null && e.ContinueExecution, "entities static sender");
            e.reader = Substitute("entities", e.reader);
        };
        Generated.InternalSaveWorld += (sender, e) =>
        {
            Require(sender is null && e.ContinueExecution && !e.useCloudSaving, "local save fields");
            Trace("save-before");
            e.ContinueExecution = false;
            e.OriginalMethod(e.useCloudSaving, e.resetTime, e.useTemps);
            Trace("save-after");
        };
        Hooks.Main.DedicatedWorldSaveCompleted += (success, _) =>
        {
            Require(success, "native durable save completion");
            Trace("save-completed");
        };
        Hooks.Main.DedicatedWorldReady += VerifyDirectCancellation;
    }

    private static void Version2(object? sender, Generated.LoadWorld_Version2EventArgs e)
    {
        Require(sender is null && e.ContinueExecution, "version2 static sender");
        Trace("version2-before");

        // Prove that a plugin can invoke the unhooked parser on a different
        // stream and preserve the original parser's resulting stream position.
        Stream source = e.reader.BaseStream;
        long position = source.Position;
        using var copy = new MemoryStream();
        source.Position = 0;
        source.CopyTo(copy);
        copy.Position = position;
        using var reader = new TrackingReader(copy);
        e.ContinueExecution = false;
        e.HookReturnValue = e.OriginalMethod(reader);
        source.Position = copy.Position;
        Require(reader.ReadCalls > 0, "replacement stream was actually parsed");

        foreach (var (section, replacement) in substitutions)
        {
            Require(replacement.ReadCalls > 0, $"{section} continuation ignored replacement reader");
            replacement.Dispose();
            Trace(section + "-reader-used");
        }
        substitutions.Clear();
        Trace("version2-after");
    }

    private static void Tiles(object? sender, Generated.LoadWorldTilesEventArgs e)
    {
        Require(sender is null && e.ContinueExecution, "tiles static sender");
        Require(e.importance.Length > 0, "importance array present");
        e.reader = Substitute("tiles", e.reader);
        e.importance = (bool[])e.importance.Clone();
    }

    private static TrackingReader Substitute(string section, BinaryReader reader)
    {
        var replacement = new TrackingReader(reader.BaseStream);
        substitutions.Add((section, replacement));
        Trace(section + "-substituted");
        return replacement;
    }

    private static void VerifyDirectCancellation()
    {
        Hooks.Main.DedicatedWorldReady -= VerifyDirectCancellation;
        Generated.LoadWorld_Version2 -= Version2;
        Generated.LoadWorldTiles -= Tiles;
        using var reader = new TrackingReader(new MemoryStream());

        int primary = 0, secondary = 0, tiles = 0;
        void First(object? sender, Generated.LoadWorld_Version2EventArgs e)
        {
            Require(sender is null && e.ContinueExecution && ReferenceEquals(e.reader, reader),
                "version2 native direct wrapper fields");
            primary++;
            e.ContinueExecution = false;
            e.HookReturnValue = 127;
            Generated.LoadWorld_Version2 -= Second;
        }
        void Second(object? _, Generated.LoadWorld_Version2EventArgs e)
        {
            Require(!e.ContinueExecution && e.HookReturnValue == 127, "shared subscriber snapshot args");
            secondary++;
        }
        void CancelTiles(object? sender, Generated.LoadWorldTilesEventArgs e)
        {
            Require(sender is null && e.ContinueExecution && ReferenceEquals(e.reader, reader) &&
                e.importance.Length == 1, "tiles native direct wrapper fields");
            e.ContinueExecution = false;
            tiles++;
        }

        Generated.LoadWorld_Version2 += First;
        Generated.LoadWorld_Version2 += Second;
        Generated.LoadWorldTiles += CancelTiles;
        try
        {
            Require(Native.LoadWorld_Version2(reader) == 127, "cancelled return forwarding");
            Require(Native.LoadWorld_Version2(reader) == 127, "cancelled return forwarding after unsubscribe");
            Native.LoadWorldTiles(reader, [true]);
            Require(primary == 2 && secondary == 1 && tiles == 1 && reader.ReadCalls == 0,
                "single invocation, snapshot subscription, and cancelled native bodies");

        }
        finally
        {
            Generated.LoadWorld_Version2 -= First;
            Generated.LoadWorld_Version2 -= Second;
            Generated.LoadWorldTiles -= CancelTiles;
        }
        var direct = Generated.InvokeLoadWorldTiles(null!, (_, _) => throw new Exception("Unexpected original call"),
            reader, [true]);
        Require(direct.ContinueExecution && ReferenceEquals(direct.reader, reader) && direct.importance.Length == 1 &&
            direct.OriginalMethod is not null, "public generated invoker");
        Trace("direct-cancellation");
    }

    private static void Require(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException("Source WorldFile hook probe: " + name);
    }

    private static void Trace(string name) => Console.WriteLine("source-world-hooks:" + name);

    private sealed class TrackingReader(Stream stream) : BinaryReader(stream, Encoding.UTF8, leaveOpen: true)
    {
        public int ReadCalls { get; private set; }
        public override byte ReadByte() { ReadCalls++; return base.ReadByte(); }
        public override bool ReadBoolean() { ReadCalls++; return base.ReadBoolean(); }
        public override short ReadInt16() { ReadCalls++; return base.ReadInt16(); }
        public override ushort ReadUInt16() { ReadCalls++; return base.ReadUInt16(); }
        public override int ReadInt32() { ReadCalls++; return base.ReadInt32(); }
        public override long ReadInt64() { ReadCalls++; return base.ReadInt64(); }
        public override string ReadString() { ReadCalls++; return base.ReadString(); }
    }
}
