using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using TerrariaRuntime;

internal static class ServerActorProbe
{
    internal static void Start()
    {
        int x = Main.spawnTileX, floor = 80;
        Console.WriteLine($"source-soa:actor-track:{x}:{floor}");
        for (int tx = x - 20; tx < x + 36; tx++)
            for (int ty = floor - 15; ty <= floor; ty++)
            {
                var tile = Main.tile[tx, ty];
                tile.ClearEverything();
                if (ty == floor) { tile.active(true); tile.type = TileID.Stone; }
            }
        Vector2 center = new(x * 16 + 8, floor * 16 - 21);
        Require(ServerPlayerActors.TryCreate("ProbeBot", center, out var bot), "create actor");
        Require(bot.SetGodMode(true) && bot.GodMode, "native actor god mode");
        Require(ServerPlayerActors.HasActors && ServerPlayerActors.IsActorSlot(bot.Slot), "owned slot");
        Require(Netplay.Clients[bot.Slot].Status == RemoteClient.ConnStatus.Free && Netplay.Clients[bot.Slot].Socket == null, "no fake connection");
        int claim = ServerPlayerActors.ClaimConnectionSlot(bot.Slot);
        Require(claim >= 0 && claim != bot.Slot, "connection reservation excludes actor");
        var initial = new HashSet<int>();
        void ObserveInitial(object? _, Hooks.NetMessage.SendDataEventArgs e)
        {
            if (e.Event != HookEvent.Before || e.RemoteClient != claim || e.Number != bot.Slot) return;
            initial.Add(e.MsgType);
            e.Result = HookResult.Cancel;
        }
        Hooks.NetMessage.SendData += ObserveInitial;
        try { NetMessage.SyncOnePlayer(bot.Slot, claim, -1); }
        finally { Hooks.NetMessage.SendData -= ObserveInitial; }
        Require(initial.Contains(MessageID.PlayerActive) && initial.Contains(MessageID.SyncPlayer) &&
            initial.Contains(MessageID.PlayerControls), "late-join actor replication");
        var remaining = new List<int>();
        try
        {
            int next;
            while ((next = ServerPlayerActors.ClaimConnectionSlot()) >= 0) remaining.Add(next);
            Require(!ServerPlayerActors.TryCreate("Full", center, out _), "reserved capacity is not overwritten");
        }
        finally { foreach (int reserved in remaining) ServerPlayerActors.ReleaseConnectionClaim(reserved); }
        ServerPlayerActors.ReleaseConnectionClaim(claim);
        Require(bot.SetMovement(false, true, false), "set controls");
        uint started = Main.GameUpdateCount;
        float startX = bot.Player.position.X;
        int movementPackets = 0;
        void Observe(object? _, Hooks.NetMessage.SendDataEventArgs e)
        {
            if (e.Event == HookEvent.Before && e.MsgType == MessageID.PlayerControls && e.Number == bot.Slot)
                movementPackets++;
        }
        Hooks.NetMessage.SendData += Observe;
        Hooks.Main.DedicatedTickCompleted += Tick;
        void Tick(TimeSpan _)
        {
            if (unchecked(Main.GameUpdateCount - started) < 30) return;
            Hooks.Main.DedicatedTickCompleted -= Tick;
            Hooks.NetMessage.SendData -= Observe;
            Require(bot.Player.position.X > startX + 4, $"native movement ({startX} -> {bot.Player.position.X})");
            Require(movementPackets > 0, "movement replication");
            Require(bot.Player.creativeGodMode, "native player update observes actor god mode");
            int slot = bot.Slot;
            Require(bot.Remove() && !bot.IsCurrent && !ServerPlayerActors.IsActorSlot(slot), "remove actor");
            Require(ServerPlayerActors.TryCreate("Replacement", center, out var replacement) && replacement.Slot == slot, "reuse slot");
            Require(!replacement.GodMode && !bot.SetGodMode(true), "retired actor god mode does not leak to reused slot");
            Require(!bot.SetMovement(true, false, false), "stale handle rejected");
            VerifyJump(replacement, x, floor);
        }
    }

    private static void VerifyJump(ServerPlayerActor actor, int x, int floor)
    {
        for (int y = floor - 2; y < floor; y++)
        {
            var tile = Main.tile[x + 3, y];
            tile.ClearEverything();
            tile.active(true);
            tile.type = TileID.Stone;
        }
        float startY = actor.Player.position.Y, highest = startY;
        uint started = Main.GameUpdateCount;
        actor.SetMovement(false, true, false);
        Hooks.Main.DedicatedTickCompleted += Tick;
        void Tick(TimeSpan _)
        {
            uint elapsed = unchecked(Main.GameUpdateCount - started);
            highest = Math.Min(highest, actor.Player.position.Y);
            if (elapsed == 10) actor.SetMovement(false, true, true);
            if (elapsed == 28) actor.SetMovement(false, true, false);
            if (elapsed < 100) return;
            Hooks.Main.DedicatedTickCompleted -= Tick;
            Require(highest < startY - 32 && actor.Player.Center.X > (x + 4) * 16,
                $"native jump over obstacle ({startY} -> {highest}, X={actor.Player.Center.X})");
            Require(actor.Remove() && !ServerPlayerActors.HasActors, "retire replacement");
            // Continue the disposable track with a short gap and an intentionally
            // unreachable gap for the Vega movement integration probe.
            ClearGap(x + 10, x + 12, floor);
            ClearGap(x + 20, x + 28, floor);
            var ore = Main.tile[x - 2, floor - 1];
            ore.ClearEverything(); ore.type = TileID.Copper; ore.active(true);
            // An isolated high wall forces a real blocked-route recovery without affecting the movement/combat track.
            for (int y = floor - 14; y < floor; y++)
            {
                var wall = Main.tile[x - 12, y]; wall.ClearEverything(); wall.type = TileID.Stone; wall.active(true);
            }
            // Place a safe spawn beyond the wide gap for the recovery integration test.
            Main.spawnTileX = x + 30;
            Main.spawnTileY = floor;
            // The diagnostic launcher owns a disposable copy; persist this
            // track explicitly rather than depend on the last-player autosave.
            Terraria.IO.WorldFile.SaveWorld();
            ServerActorCombatProbe.Start(x, floor);
        }
    }

    private static void ClearGap(int firstX, int endX, int floor)
    {
        for (int x = firstX; x < endX; x++)
            for (int y = floor; y <= floor + 5; y++) Main.tile[x, y].ClearEverything();
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("Server actor regression: " + message);
    }
}
