using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using TerrariaRuntime;

/// <summary>Native remote-player fixture, deliberately no client packets or fake production session.</summary>
internal static class ServerActorHumanDuelProbe
{
    internal static void Start(int x, int floor)
    {
        Vector2 center = new(x * 16 + 8, floor * 16 - 21);
        Require(ServerPlayerActors.TryCreate("HumanDuelBot", center, out var actor), "actor");
        int slot = ServerPlayerActors.ClaimConnectionSlot();
        int neutralSlot = ServerPlayerActors.ClaimConnectionSlot();
        Require(slot >= 0 && neutralSlot >= 0, "fixture slot claims");
        var human = CreatePlayer(slot, center + new Vector2(23, 0), "NativeParticipant");
        var neutral = CreatePlayer(neutralSlot, human.Center, "NativeNeutral");
        actor.Player.inventory[0].SetDefaults(ItemID.WoodenSword);
        bool authorized = true;
        int targetLife = 100;
        NPC? staleProjectileBystander = null;
        Require(actor.StartHumanDuel(human, () => authorized, type => type == ItemID.WoodenSword), "enroll opted-in player");
        Require(actor.HumanDuelOpponent == human && actor.Player.hostile, "exact enrollment");
        actor.SetWeaponUse(0, human.Center);
        uint start = Main.GameUpdateCount;
        Hooks.Main.DedicatedTickCompleted += BotHit;

        void BotHit(TimeSpan _)
        {
            if (human.statLife >= 100 && Main.GameUpdateCount - start < 150) return;
            Hooks.Main.DedicatedTickCompleted -= BotHit;
            Require(human.statLife < 100 && neutral.statLife == 100, "scoped native bot hit");
            actor.StopWeaponUse();
            human.velocity = Vector2.Zero;
            human.Center = actor.Player.Center + new Vector2(23, 0);
            human.ChangeDir(-1);
            human.inventory[0].SetDefaults(ItemID.WoodenSword);
            human.releaseUseItem = true;
            human.lastItemUseAttemptSuccess = true;
            human.controlUseItem = true;
            start = Main.GameUpdateCount;
            Hooks.Main.DedicatedTickCompleted += HumanHit;
        }

        void HumanHit(TimeSpan _)
        {
            if (actor.Player.statLife >= 100 && Main.GameUpdateCount - start < 160)
            {
                human.controlUseItem = true;
                human.lastItemUseAttemptSuccess = true;
                return;
            }
            Hooks.Main.DedicatedTickCompleted -= HumanHit;
            Require(actor.Player.statLife < 100 && neutral.statLife == 100, "native remote melee hit without client damage");
            human.controlUseItem = false;
            actor.StopWeaponUse();
            actor.Player.Center = center;
            actor.Player.velocity = Vector2.Zero;
            human.Center = neutral.Center = center - new Vector2(100, 0);
            human.velocity = neutral.velocity = Vector2.Zero;
            actor.Player.inventory[1].SetDefaults(ItemID.WoodenBow);
            actor.Player.inventory[54].SetDefaults(ItemID.WoodenArrow);
            actor.Player.inventory[54].stack = 40;
            targetLife = human.statLife;
            start = Main.GameUpdateCount;
            Hooks.Main.DedicatedTickCompleted += Bow;
        }

        void Bow(TimeSpan _)
        {
            if (Main.GameUpdateCount - start < 80) return;
            Require(actor.SetWeaponUse(1, human.Center), "enroll actor ranged weapon");
            if (human.statLife >= targetLife && Main.GameUpdateCount - start < 260) return;
            Hooks.Main.DedicatedTickCompleted -= Bow;
            Require(human.statLife < targetLife && actor.Player.inventory[54].stack < 40,
                "native scoped bot projectile hit");
            Require(neutral.statLife == 100, "neutral player not hit by projectile");
            actor.StopWeaponUse();
            foreach (var projectile in Main.projectile)
                if (ServerPlayerActors.TryGetProjectileActor(projectile, out var owner) &&
                    ReferenceEquals(owner, actor)) projectile.Despawn();
            human.Center = neutral.Center = center - new Vector2(180, 0);
            human.velocity = neutral.velocity = Vector2.Zero;
            targetLife = human.statLife;
            start = Main.GameUpdateCount;
            Hooks.Main.DedicatedTickCompleted += OldProjectile;
        }

        void OldProjectile(TimeSpan _)
        {
            if (Main.GameUpdateCount - start < 100) return;
            Require(actor.SetWeaponUse(1, human.Center), "second actor shot");
            var old = Main.projectile.FirstOrDefault(projectile =>
                ServerPlayerActors.TryGetHumanDuelProjectileTarget(projectile, out var target) && ReferenceEquals(target, human));
            if (old is null && Main.GameUpdateCount - start < 200) return;
            Hooks.Main.DedicatedTickCompleted -= OldProjectile;
            Require(old is not null, "projectile was bound at launch");
            actor.StopDuel();
            Require(actor.StartHumanDuel(human, () => authorized, type => type == ItemID.WoodenSword), "new human duel generation");
            Require(!ServerPlayerActors.TryGetHumanDuelProjectileTarget(old!, out var staleTarget), "old arrow lost authorization");
            actor.StopWeaponUse();
            int npcSlot = NPC.NewNPC(new Terraria.DataStructures.EntitySource_DebugCommand(), (int)center.X - 110, floor * 16, NPCID.BlueSlime);
            staleProjectileBystander = Main.npc[npcSlot];
            staleProjectileBystander.aiStyle = 0;
            staleProjectileBystander.noGravity = true;
            staleProjectileBystander.Center = center - new Vector2(110, 0);
            staleProjectileBystander.life = staleProjectileBystander.lifeMax = 100;
            start = Main.GameUpdateCount;
            Hooks.Main.DedicatedTickCompleted += VerifyOldProjectile;
        }

        void VerifyOldProjectile(TimeSpan _)
        {
            if (Main.GameUpdateCount - start < 90) return;
            Hooks.Main.DedicatedTickCompleted -= VerifyOldProjectile;
            Require(human.statLife == targetLife && neutral.statLife == 100,
                "old arrow did not hit a new human duel or neutral player");
            Require(staleProjectileBystander?.life == 100, "old arrow did not fall back to PvE");
            staleProjectileBystander!.active = false;
            Console.WriteLine("source-soa:actor-human-ranged:PASS");
            authorized = false;
            actor.SetWeaponUse(0, human.Center);
            start = Main.GameUpdateCount;
            Hooks.Main.DedicatedTickCompleted += Retire;
        }

        void Retire(TimeSpan _)
        {
            if (Main.GameUpdateCount - start < 60) return;
            Hooks.Main.DedicatedTickCompleted -= Retire;
            Require(actor.HumanDuelOpponent == null && !actor.Player.hostile, "authorization revoked");
            human.active = neutral.active = false;
            Main.player[slot] = new Player { whoAmI = slot };
            Main.player[neutralSlot] = new Player { whoAmI = neutralSlot };
            Require(!actor.StartHumanDuel(human, () => true, _ => true), "retired player reference rejected");
            actor.Remove();
            ServerPlayerActors.ReleaseConnectionClaim(slot);
            ServerPlayerActors.ReleaseConnectionClaim(neutralSlot);
            Console.WriteLine("source-soa:actor-human-melee:PASS");
            // Leave one real native owner alive for actual dedicated-world shutdown.
            Require(ServerPlayerActors.TryCreate("WorldRetirement", center, out var retiring), "world retirement actor");
            Require(retiring.SetGodMode(true), "world retirement god mode");
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                Require(!retiring.IsCurrent && !ServerPlayerActors.HasActors && !retiring.Player.active,
                    "world shutdown retired all native actors");
                Console.WriteLine("source-soa:actor-world-retired:PASS");
            };
            Console.WriteLine("source-soa:server-actors:PASS");
        }
    }

    private static Player CreatePlayer(int slot, Vector2 center, string name)
    {
        var player = new Player { whoAmI = slot, name = name, active = true, hostile = true, statLife = 100, statLifeMax = 100 };
        player.Center = center;
        Main.player[slot] = player;
        return player;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Server actor regression: human duel " + message);
    }
}
