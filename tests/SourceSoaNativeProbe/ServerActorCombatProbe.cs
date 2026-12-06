using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using TerrariaRuntime;

internal static class ServerActorCombatProbe
{
    internal static void Start(int x, int floor)
    {
        var center = new Vector2(x * 16 + 8, floor * 16 - 21);
        if (!ServerPlayerActors.TryCreate("CombatProbe", center, out var actor)) throw new InvalidOperationException("combat actor");
        actor.Player.inventory[0].SetDefaults(ItemID.CactusSword);
        actor.Player.inventory[1].SetDefaults(ItemID.BorealWoodBow);
        actor.Player.inventory[54].SetDefaults(ItemID.FlamingArrow);
        actor.Player.inventory[54].stack = 40;
        var npc = Spawn(center + new Vector2(23, 0), floor);
        int life = npc.life, minMana = 20;
        if (!actor.SetWeaponUse(0, npc.Center)) throw new InvalidOperationException("sword intent");
        uint start = Main.GameUpdateCount;
        Hooks.Main.DedicatedTickCompleted += Melee;
        void Melee(TimeSpan _)
        {
            if (npc.life >= life && Main.GameUpdateCount - start < 120) return;
            Hooks.Main.DedicatedTickCompleted -= Melee;
            if (npc.life >= life) throw new InvalidOperationException("native actor melee did not damage NPC");
            actor.StopWeaponUse();
            npc.active = false;
            npc = Spawn(center - new Vector2(100, 0), floor);
            life = npc.life;
            start = Main.GameUpdateCount;
            if (!actor.TryGetWeaponShot(actor.Player.inventory[1], out int ammo, out int projectile) ||
                ammo != ItemID.FlamingArrow || projectile != ProjectileID.FireArrow)
                throw new InvalidOperationException("native selected ammunition was not resolved");
            actor.SetWeaponUse(1, npc.Center, static (_, _, projectileType) => projectileType != ProjectileID.FireArrow);
            Hooks.Main.DedicatedTickCompleted += DeniedArrow;
        }

        void DeniedArrow(TimeSpan _)
        {
            if (Main.GameUpdateCount - start < 45) return;
            Hooks.Main.DedicatedTickCompleted -= DeniedArrow;
            if (npc.life != life || actor.Player.inventory[54].stack != 40)
                throw new InvalidOperationException("denied selected projectile was fired or consumed ammo");
            start = Main.GameUpdateCount;
            actor.SetWeaponUse(1, npc.Center);
            Hooks.Main.DedicatedTickCompleted += Bow;
        }
        void Bow(TimeSpan _)
        {
            if (npc.life >= life && Main.GameUpdateCount - start < 180) return;
            Hooks.Main.DedicatedTickCompleted -= Bow;
            if (npc.life >= life || actor.Player.inventory[54].stack >= 40)
                throw new InvalidOperationException("native actor bow did not damage NPC and consume ammo");
            npc.active = false;
            actor.StopWeaponUse();
            npc = Spawn(center - new Vector2(120, 0), floor);
            life = npc.life;
            actor.Player.inventory[3].SetDefaults(ItemID.TheUndertaker);
            actor.Player.inventory[55].SetDefaults(ItemID.SilverBullet);
            actor.Player.inventory[55].stack = 40;
            start = Main.GameUpdateCount;
            actor.SetWeaponUse(3, npc.Center);
            Hooks.Main.DedicatedTickCompleted += Gun;
        }
        void Gun(TimeSpan _)
        {
            if (npc.life >= life && Main.GameUpdateCount - start < 180) return;
            Hooks.Main.DedicatedTickCompleted -= Gun;
            if (npc.life >= life || actor.Player.inventory[55].stack >= 40)
                throw new InvalidOperationException("native actor gun did not damage NPC and consume ammo");
            npc.active = false;
            actor.StopWeaponUse();
            npc = Spawn(center - new Vector2(100, 0), floor);
            life = npc.life;
            actor.Player.inventory[6].SetDefaults(ItemID.AmethystStaff);
            actor.Player.statMana = 20;
            minMana = 20;
            start = Main.GameUpdateCount;
            actor.SetWeaponUse(6, npc.Center);
            Hooks.Main.DedicatedTickCompleted += Magic;
        }

        void Magic(TimeSpan _)
        {
            minMana = Math.Min(minMana, actor.Player.statMana);
            if (npc.life >= life && Main.GameUpdateCount - start < 220) return;
            Hooks.Main.DedicatedTickCompleted -= Magic;
            if (npc.life >= life || minMana >= 20)
                throw new InvalidOperationException("native actor magic did not damage NPC and pay mana");
            npc.active = false;
            actor.StopWeaponUse();
            actor.Player.inventory[2].SetDefaults(ItemID.LesserHealingPotion);
            actor.Player.inventory[2].stack = 2;
            actor.Player.statLife = 30;
            actor.Player.QuickHeal();
            if (actor.Player.statLife <= 30 || actor.Player.inventory[2].stack != 1 || actor.Player.potionDelay <= 0)
                throw new InvalidOperationException("native actor healing failed");
            actor.Remove();
            if (Main.projectile.Any(p => p != null && p.active && (int)p.owner == actor.Slot))
                throw new InvalidOperationException("retired actor projectile leaked");
            ServerActorWeaponVariantsProbe.Start(x, floor);
        }
    }

    private static NPC Spawn(Vector2 position, int floor)
    {
        int slot = NPC.NewNPC(new EntitySource_DebugCommand(), (int)position.X, floor * 16, NPCID.BlueSlime);
        var npc = Main.npc[slot];
        npc.aiStyle = 0;
        npc.noGravity = true;
        npc.Center = position;
        npc.life = npc.lifeMax = 100;
        return npc;
    }
}
