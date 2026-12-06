using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using TerrariaRuntime;

internal static class ServerActorSummonProbe
{
    private static readonly (int Item, int Projectile)[] cases =
    [
        (ItemID.SlimeStaff, ProjectileID.BabySlime),
        (ItemID.BabyBirdStaff, ProjectileID.BabyBird),
        (ItemID.FlinxStaff, ProjectileID.FlinxMinion)
    ];

    internal static void Start(int x, int floor)
    {
        Vector2 center = new(x * 16 + 8, floor * 16 - 21);
        Require(ServerPlayerActors.TryCreate("Summoner", center, out var actor), "owner creation");
        int index = 0, phase = 0, minMana = 100;
        bool allowed = true;
        uint start = Main.GameUpdateCount;
        NPC? target = null;
        Projectile? minion = null;
        ProjectileKey key = default;
        Hooks.Main.DedicatedTickCompleted += Tick;

        void Tick(TimeSpan _)
        {
            if (phase == 0)
            {
                if (actor.Player.itemAnimation != 0 || actor.Player.itemTime != 0) return;
                if (index == cases.Length)
                {
                    Hooks.Main.DedicatedTickCompleted -= Tick;
                    actor.Remove();
                    Console.WriteLine("source-soa:actor-summon:PASS");
                    ServerActorDuelProbe.Start(x, floor);
                    return;
                }
                var test = cases[index];
                actor.Player.inventory[0].SetDefaults(test.Item);
                actor.Player.statMana = actor.Player.statManaMax = actor.Player.statManaMax2 = 100;
                minMana = 100;
                int slot = NPC.NewNPC(new EntitySource_DebugCommand(), (int)center.X - 45, floor * 16, NPCID.BlueSlime);
                target = Main.npc[slot];
                target.aiStyle = 0;
                target.noGravity = true;
                target.Center = center - new Vector2(45, 0);
                target.life = target.lifeMax = 500;
                allowed = true;
                Require(actor.TryGetWeaponShot(actor.Player.inventory[0], out int ammo, out int projectile) &&
                    ammo == 0 && projectile == test.Projectile, "actual staff projectile");
                Require(actor.SetWeaponUse(0, target.Center, (_, _, _) => allowed), "summon cast");
                phase = 1;
                start = Main.GameUpdateCount;
                return;
            }
            if (phase == 1)
            {
                minMana = Math.Min(minMana, actor.Player.statMana);
                if (minion == null)
                {
                    minion = Main.projectile.FirstOrDefault(p => p.type == cases[index].Projectile &&
                        ServerPlayerActors.TryGetProjectileActor(p, out var owner) && ReferenceEquals(owner, actor));
                    if (minion != null) key = minion.key;
                }
                if (Main.GameUpdateCount - start < 140) return;
                Require(minion != null && minion.active && minion.key.Equals(key) &&
                    actor.HasActiveSummon(actor.Player.inventory[0]), $"persistent {cases[index].Item}");
                Require(actor.Player.ownedProjectileCounts[cases[index].Projectile] == 1, "native projectile cache sees the persistent summon");
                Require(target!.life < 500, $"native minion damage {cases[index].Item}");
                Require(minMana == 100 - actor.Player.inventory[0].mana, $"native mana cost {cases[index].Item}: {minMana}/{actor.Player.inventory[0].mana}");
                Require(Main.projectile.Count(p => p.minion && ServerPlayerActors.TryGetProjectileActor(p, out var owner) &&
                    ReferenceEquals(owner, actor)) == 1, "one owned summon");
                // Revocation is enforced even when the actor is not using the item.
                actor.StopWeaponUse();
                allowed = false;
                phase = 2;
                start = Main.GameUpdateCount;
                return;
            }
            if (Main.GameUpdateCount - start < 3) return;
            Require(!actor.HasActiveSummon(actor.Player.inventory[0]) && !minion!.active,
                "immediate revocation and silent despawn");
            Require(!actor.Player.buffType.Contains(actor.Player.inventory[0].buffType), "summon buff cleared");
            Require(actor.Player.ownedProjectileCounts[cases[index].Projectile] == 0, "native projectile cache clears retired ownership");
            target!.active = false;
            target = null;
            minion = null;
            index++;
            phase = 0;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Server actor regression: summon " + message);
    }
}
