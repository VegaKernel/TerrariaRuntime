using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using TerrariaRuntime;

internal static class ServerActorWeaponVariantsProbe
{
    private static readonly (int Weapon, int Ammo, int Projectile)[] cases =
    [
        (ItemID.WoodenBow, ItemID.FrostburnArrow, ProjectileID.FrostburnArrow),
        (ItemID.WoodenBow, ItemID.UnholyArrow, ProjectileID.UnholyArrow),
        (ItemID.WoodenBow, ItemID.JestersArrow, ProjectileID.JestersArrow),
        (ItemID.Musket, ItemID.TungstenBullet, ProjectileID.Bullet),
        (ItemID.PhoenixBlaster, ItemID.MusketBall, ProjectileID.Bullet),
        (ItemID.Musket, ItemID.MeteorShot, ProjectileID.MeteorShot),
        (ItemID.Musket, ItemID.CursedBullet, ProjectileID.CursedBullet),
        (ItemID.Musket, ItemID.IchorBullet, ProjectileID.IchorBullet),
        (ItemID.Musket, ItemID.VenomBullet, ProjectileID.VenomBullet),
        (ItemID.Musket, ItemID.ChlorophyteBullet, ProjectileID.ChlorophyteBullet),
        (ItemID.Shotgun, ItemID.MusketBall, ProjectileID.Bullet),
        (ItemID.Boomstick, ItemID.MusketBall, ProjectileID.Bullet),
        (ItemID.TacticalShotgun, ItemID.MusketBall, ProjectileID.Bullet),
        (ItemID.TopazStaff, 0, ProjectileID.TopazBolt),
        (ItemID.SapphireStaff, 0, ProjectileID.SapphireBolt),
        (ItemID.EmeraldStaff, 0, ProjectileID.EmeraldBolt),
        (ItemID.RubyStaff, 0, ProjectileID.RubyBolt),
        (ItemID.DiamondStaff, 0, ProjectileID.DiamondBolt),
        (ItemID.AmberStaff, 0, ProjectileID.AmberBolt)
    ];

    private static int ExpectedBuff(int ammo) => ammo switch
    {
        ItemID.CursedBullet => BuffID.CursedInferno,
        ItemID.IchorBullet => BuffID.Ichor,
        ItemID.VenomBullet => BuffID.Venom,
        _ => 0
    };

    internal static void Start(int x, int floor)
    {
        Vector2 center = new(x * 16 + 8, floor * 16 - 21);
        if (!ServerPlayerActors.TryCreate("WeaponVariants", center, out var actor)) throw new InvalidOperationException("weapon variants actor");
        int index = 0, minMana = 100, peakPellets = 0;
        NPC? target = null;
        uint start = Main.GameUpdateCount;
        var spawnedPellets = new HashSet<int>();
        void ObserveSpawn(object? _, Hooks.NetMessage.SendDataEventArgs e)
        {
            if (e.Event == HookEvent.Before && e.MsgType == MessageID.SyncProjectile &&
                (uint)e.Number < Main.projectile.Length &&
                ServerPlayerActors.TryGetProjectileActor(Main.projectile[e.Number], out var owner) &&
                ReferenceEquals(owner, actor))
                spawnedPellets.Add(e.Number);
        }
        Hooks.NetMessage.SendData += ObserveSpawn;
        Hooks.Main.DedicatedTickCompleted += Tick;

        void Tick(TimeSpan _)
        {
            if (target is null)
            {
                if (actor.Player.itemAnimation != 0 || actor.Player.itemTime != 0) return;
                if (index == cases.Length)
                {
                    Hooks.Main.DedicatedTickCompleted -= Tick;
                    Hooks.NetMessage.SendData -= ObserveSpawn;
                    actor.Remove();
                    Console.WriteLine("source-soa:actor-weapon-variants:PASS");
                    ServerActorSummonProbe.Start(x, floor);
                    return;
                }
                var test = cases[index];
                actor.Player.inventory[0].SetDefaults(test.Weapon);
                actor.Player.inventory[54].SetDefaults(test.Ammo);
                if (test.Ammo > 0) actor.Player.inventory[54].stack = 40;
                actor.Player.statMana = actor.Player.statManaMax = actor.Player.statManaMax2 = 100;
                minMana = 100;
                peakPellets = 0;
                spawnedPellets.Clear();
                int slot = NPC.NewNPC(new EntitySource_DebugCommand(), (int)center.X - 100, floor * 16, NPCID.BlueSlime);
                target = Main.npc[slot];
                target.aiStyle = 0;
                target.noGravity = true;
                // Make first-shot scatter qualification independent of random
                // pellet spread; the target is still separate from the actor.
                if (test.Weapon is ItemID.Shotgun or ItemID.Boomstick or ItemID.TacticalShotgun)
                {
                    target.width = 40;
                    target.height = 64;
                    target.Center = center - new Vector2(60, 12);
                }
                else target.Center = center - new Vector2(100, 0);
                target.life = target.lifeMax = 100;
                int buff = ExpectedBuff(test.Ammo);
                if (buff != 0) target.buffImmune[buff] = false;
                if (!actor.TryGetWeaponShot(actor.Player.inventory[0], out int ammo, out int projectile) ||
                    ammo != test.Ammo || projectile != test.Projectile)
                    throw new InvalidOperationException($"Server actor regression: weapon {test.Weapon} selected {ammo}/{projectile}");
                actor.SetWeaponUse(0, target.Center);
                start = Main.GameUpdateCount;
                return;
            }
            var testWeapon = cases[index].Weapon;
            int minimumPellets = testWeapon switch
            {
                ItemID.Shotgun => 4,
                ItemID.Boomstick => 3,
                ItemID.TacticalShotgun => 6,
                _ => 0
            };
            if (minimumPellets > 0)
            {
                int activePellets = spawnedPellets.Count;
                if (activePellets > 0 && peakPellets == 0)
                {
                    if (activePellets < minimumPellets || actor.Player.inventory[54].stack != 39)
                        throw new InvalidOperationException($"Server actor regression: scatter weapon {testWeapon} produced {activePellets} pellets, ammo={actor.Player.inventory[54].stack}.");
                    actor.StopWeaponUse();
                }
                peakPellets = Math.Max(peakPellets, activePellets);
            }
            minMana = Math.Min(minMana, actor.Player.statMana);
            if (target.life >= 100 && Main.GameUpdateCount - start < 240) return;
            var current = cases[index];
            if (peakPellets < minimumPellets || target.life >= 100 || (current.Ammo > 0 ? actor.Player.inventory[54].stack >= 40 : minMana >= 100))
                throw new InvalidOperationException($"Server actor regression: weapon {current.Weapon} did not damage and pay its cost");
            int expectedBuff = ExpectedBuff(current.Ammo);
            if (expectedBuff != 0 && !target.buffType.Contains(expectedBuff))
                throw new InvalidOperationException($"Server actor regression: projectile {current.Projectile} did not apply native buff {expectedBuff}.");
            actor.StopWeaponUse();
            target.active = false;
            target = null;
            foreach (var projectile in Main.projectile)
                if (ServerPlayerActors.TryGetProjectileActor(projectile, out var owner) && ReferenceEquals(owner, actor)) projectile.Despawn();
            index++;
        }
    }
}
