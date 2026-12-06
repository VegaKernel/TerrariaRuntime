using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using TerrariaRuntime;

internal static class ServerActorDuelProbe
{
    internal static void Start(int x, int floor)
    {
        var center = new Vector2(x * 16 + 8, floor * 16 - 21);
        Require(ServerPlayerActors.TryCreate("DuelA", center, out var attacker), "attacker");
        Require(ServerPlayerActors.TryCreate("DuelB", center + new Vector2(23, 0), out var target), "opponent");
        Require(ServerPlayerActors.TryCreate("DuelNeutral", center + new Vector2(23, 0), out var neutral), "neutral");
        Require(attacker.Id != target.Id && attacker.Id != neutral.Id, "actor identity");
        int neutralLife = neutral.Player.statLife, targetLife = target.Player.statLife;
        attacker.Player.inventory[0].SetDefaults(ItemID.WoodenSword);
        attacker.Player.inventory[1].SetDefaults(ItemID.WoodenBow);
        attacker.Player.inventory[54].SetDefaults(ItemID.WoodenArrow);
        attacker.Player.inventory[54].stack = 40;
        Require(attacker.StartDuel(target) && target.DuelOpponent == attacker, "reciprocal duel");
        Require(!attacker.Player.hostile && !target.Player.hostile, "no human PvP participation");
        Require(attacker.SetWeaponUse(0, target.Player.Center), "melee");
        uint started = Main.GameUpdateCount;
        Hooks.Main.DedicatedTickCompleted += Melee;

        void Melee(TimeSpan _)
        {
            if (target.Player.statLife >= targetLife && Main.GameUpdateCount - started < 120) return;
            Hooks.Main.DedicatedTickCompleted -= Melee;
            Require(target.Player.statLife < targetLife, "native melee damage");
            Require(neutral.Player.statLife == neutralLife, "neutral actor not hit");
            attacker.StopWeaponUse();
            target.Player.Center = center - new Vector2(100, 0);
            target.Player.velocity = Vector2.Zero;
            neutral.Player.Center = target.Player.Center;
            targetLife = target.Player.statLife;
            started = Main.GameUpdateCount;
            Hooks.Main.DedicatedTickCompleted += Bow;
        }

        void Bow(TimeSpan _)
        {
            if (Main.GameUpdateCount - started < 80) return; // Native melee immunity expires.
            attacker.SetWeaponUse(1, target.Player.Center);
            if (target.Player.statLife >= targetLife && Main.GameUpdateCount - started < 260) return;
            Hooks.Main.DedicatedTickCompleted -= Bow;
            Require(target.Player.statLife < targetLife && attacker.Player.inventory[54].stack < 40, "native ranged duel damage");
            Require(neutral.Player.statLife == neutralLife, "neutral actor not hit by projectile");
            attacker.StopWeaponUse();
            targetLife = target.Player.statLife;
            started = Main.GameUpdateCount;
            Hooks.Main.DedicatedTickCompleted += OldProjectile;
        }

        void OldProjectile(TimeSpan _)
        {
            if (Main.GameUpdateCount - started < 100) return;
            attacker.SetWeaponUse(1, target.Player.Center);
            bool shot = Main.projectile.Any(p => ServerPlayerActors.TryGetProjectileActor(p, out var owner) && ReferenceEquals(owner, attacker));
            if (!shot && Main.GameUpdateCount - started < 200) return;
            Hooks.Main.DedicatedTickCompleted -= OldProjectile;
            Require(shot, "projectile exists before replacing duel");
            attacker.StopDuel();
            Require(attacker.StartDuel(target), "new duel generation");
            attacker.StopWeaponUse();
            started = Main.GameUpdateCount;
            Hooks.Main.DedicatedTickCompleted += VerifyRetiredProjectile;
        }

        void VerifyRetiredProjectile(TimeSpan _)
        {
            if (Main.GameUpdateCount - started < 90) return;
            Hooks.Main.DedicatedTickCompleted -= VerifyRetiredProjectile;
            Require(target.Player.statLife == targetLife, "prior duel projectile did not hit new duel");
            attacker.StopDuel();
            Require(attacker.DuelOpponent == null && target.DuelOpponent == null, "retire duel");
            var id = target.Id;
            int slot = target.Slot;
            target.Remove();
            Require(ServerPlayerActors.TryCreate("DuelReplacement", center, out var replacement) &&
                replacement.Slot == slot && replacement.Id != id && replacement.DuelOpponent == null,
                "slot reuse does not inherit duel");
            attacker.Remove();
            neutral.Remove();
            replacement.Remove();
            Console.WriteLine("source-soa:server-actor-duels:PASS");
            ServerActorHumanDuelProbe.Start(x, floor);
        }
    }

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException("Server actor regression: duel " + description);
    }
}
