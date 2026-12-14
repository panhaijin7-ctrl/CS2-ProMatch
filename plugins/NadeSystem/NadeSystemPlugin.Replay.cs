using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Events;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.UserMessages;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NadeSystem;

public partial class NadeSystemPlugin : BasePlugin
{
    // ═══════════════════════════════════════════════════════════
    //  Grenade Replay
    // ═══════════════════════════════════════════════════════════

    // * Validates limits and commits a configured grenade replay
    private bool TryReplay(CCSPlayerController bot, GrenadeData g, List<CCSPlayerController> allControllers,
        float? flashRatio = null)
    {
        if (_botNadesMode == "off") return false;
        // In case the bot has been taken over
        bool isTakenOver = bot.HasBeenControlledByPlayerThisRound;
        if (isTakenOver) return false;

        var gtype = g.GrenadeType; // lowercase since LoadDb

        // ── Round limit checks ─────────────────────────────────
        // Less mode: per-bot limits (1 smoke, 1 molotov, 1 HE,
        // ammo_grenade_limit_flashbang flashes, total <= 4 per round).
        if (_botNadesMode == "less")
        {
            if (!LessModeAllows(gtype, (uint)bot.Index)) return false;
        }
        else if (_botNadesMode == "normal")
        {
            int teamNum = bot.TeamNum;
            int teamSize = allControllers
                .Count(p => p.IsValid && p.IsBot && (int)p.TeamNum == teamNum);
            if (teamSize < 1) teamSize = 1;

            if (!_roundCountByTeam.TryGetValue(teamNum, out var teamCount))
                teamCount = new RoundCounter();

            // Purchase limit: flash + he + molotov <= 3 * bot count on this side.
            // Smoke is compulsory for each bot to buy.
            if (gtype is "flash" or "he" or "molotov")
            {
                int optionalTotal = teamCount.Flash + teamCount.HE + teamCount.Molotov;
                if (_matchInventory) optionalTotal += PendingLineups(teamNum);
                if (optionalTotal >= 3 * teamSize) return false;
            }

            if (gtype == "flash")
            {
                var cv  = ConVar.Find("ammo_grenade_limit_flashbang");
                int max = (cv?.GetPrimitiveValue<int>() ?? 2) * teamSize;
                int reserved = _matchInventory ? PendingLineups(teamNum, "flash") : 0;
                if (teamCount.Flash + reserved >= max) return false;
            }
            else
            {
                int used = gtype switch
                {
                    "smoke"   => teamCount.Smoke,
                    "he"      => teamCount.HE,
                    "molotov" => teamCount.Molotov,
                    _         => 99,
                };
                if (_matchInventory) used += PendingLineups(teamNum, gtype);
                if (used >= teamSize) return false;
            }
        }
        // The only two differences between more and normal modes are the round limit and the early smoke limit
        else if (_botNadesMode == "max" || _botNadesMode == "more")
        {
            // no limits
        }

        if (_matchInventory)
            return BeginMatchThrow(bot, g, () =>
            {
                CountReleasedLineup(bot, g);
                RememberFlashRatio(bot, flashRatio);
            });
        if (!AuthorizeThrow(bot, gtype)) return false;

        _replayBots.Add((uint)bot.Index);
        CountReleasedLineup(bot, g);
        SpawnRecordedProjectile(bot, g, flashRatio);
        AddTimer(1f, () => _replayBots.Remove((uint)bot.Index));
        return true;
    }

    private void RememberFlashRatio(CCSPlayerController bot, float? ratio)
    {
        if (ratio.HasValue) _botFlashRatioWindow[(uint)bot.Index] = (Server.CurrentTime + 12f, ratio.Value);
    }

    private void CountReleasedLineup(CCSPlayerController bot, GrenadeData g)
    {
        string gtype = g.GrenadeType;
        RegisterCooldown(g.Id, gtype);
        IncrementCount(gtype, bot.TeamNum);
        // Less mode: per-bot round count
        if (_botNadesMode == "less")
            IncrementBotCount(gtype, (uint)bot.Index);
        // Normal/Less Mode early smoke limit
        if ((_botNadesMode == "normal" || _botNadesMode == "less") && gtype == "smoke"
            && _freezeEndTime > 0f && Server.CurrentTime - _freezeEndTime < FirstSmokeWindow)
        {
            _earlySmokeCountByTeam.TryGetValue(bot.TeamNum, out int cnt);
            _earlySmokeCountByTeam[bot.TeamNum] = cnt + 1;
        }
    }

    // * Creates a grenade projectile with the recorded position and velocity
    private void SpawnProjectile(CCSPlayerController bot, GrenadeData g)
        => SpawnRecordedProjectile(bot, g, null);

    private void SpawnRecordedProjectile(CCSPlayerController bot, GrenadeData g, float? flashRatio)
    {
        // ── Item definition indices (weapon_def_index) ────────────
        // The native Create() functions require the item def index.
        static ushort GetItemIndex(string t) => t switch
        {
            "smoke"   => 45,
            "flash"   => 43,
            "he"      => 44,
            _         => 45,
        };

        var gtype    = g.GrenadeType.ToLowerInvariant();
        var origin   = new Vector(g.ProjectilePosition.X,
                                  g.ProjectilePosition.Y,
                                  g.ProjectilePosition.Z);
        var velocity = new Vector(g.ProjectileVelocity.X,
                                  g.ProjectileVelocity.Y,
                                  g.ProjectileVelocity.Z);

        // Angles derived from velocity (nade model orientation only, not trajectory)
        float yaw   =  MathF.Atan2(velocity.Y, velocity.X) * (180f / MathF.PI);
        float hDist =  MathF.Sqrt(velocity.X * velocity.X + velocity.Y * velocity.Y);
        float pitch = -MathF.Atan2(velocity.Z, hDist)      * (180f / MathF.PI);
        var angles  =  new QAngle(pitch, yaw, 0f);

        var teamNum  = bot.TeamNum;
        var itemDef  = (int)GetItemIndex(gtype);

        uint scheduledPawn = bot.PlayerPawn.Raw;
        Server.NextFrame(() =>
        {
            try
            {
                if (!bot.IsValid || !bot.PawnIsAlive || bot.HasBeenControlledByPlayerThisRound
                    || bot.PlayerPawn.Raw != scheduledPawn || _roundOver || _botNadesMode == "off") return;
                var botPawn = bot.PlayerPawn.Value;
                if (botPawn == null || !botPawn.IsValid) return;
                var held = _matchInventory ? HeldGrenade(bot, gtype) : null;
                if (_matchInventory && held == null) return;

                // ── FLASH — CreateEntityByName is sufficient ───────────
                // No native factory needed.
                if (gtype == "flash")
                {
                    var flash = Utilities.CreateEntityByName<CFlashbangProjectile>(
                        "flashbang_projectile");
                    if (flash == null)
                    {
                        Server.PrintToConsole("[NadeSystem] flash CreateEntityByName null");
                        return;
                    }
                    flash.TeamNum             = teamNum;
                    flash.Thrower.Raw         = botPawn.EntityHandle.Raw;
                    flash.OriginalThrower.Raw = botPawn.EntityHandle.Raw;
                    flash.OwnerEntity.Raw     = botPawn.EntityHandle.Raw;
                    flash.InitialPosition.X   = origin.X;
                    flash.InitialPosition.Y   = origin.Y;
                    flash.InitialPosition.Z   = origin.Z;
                    flash.InitialVelocity.X   = velocity.X;
                    flash.InitialVelocity.Y   = velocity.Y;
                    flash.InitialVelocity.Z   = velocity.Z;
                    flash.Elasticity          = 0.33f;
                    flash.Teleport(origin, angles, velocity);
                    flash.DispatchSpawn();
                    flash.Teleport(origin, angles, velocity);
                    if (!ConfirmProjectile(bot, gtype, held, flash)) return;
                    RememberFlashRatio(bot, flashRatio);
                    if (!_competitiveMatch)
                    {
                        float immuneUntil = Server.CurrentTime + 2f;
                        foreach (var teammate in Utilities
                            .FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller"))
                        {
                            if (!teammate.IsValid || !teammate.IsBot) continue;
                            if ((int)teammate.TeamNum != (int)bot.TeamNum) continue;
                            _botFlashImmunityUntil[(uint)teammate.Index] = immuneUntil;
                        }
                    }
                    Server.PrintToConsole(
                        $"[NadeSystem] Replayed [flash] id={g.Id[..8]}... " +
                        $"bot=[{bot.PlayerName}] " +
                        $"origin=({origin.X:F0},{origin.Y:F0},{origin.Z:F0}) " +
                        $"vel=({velocity.X:F1},{velocity.Y:F1},{velocity.Z:F1})");
                    return;
                }

                // ── DECOY — CreateEntityByName ─────────────────────────────
                if (gtype == "decoy")
                {
                    var decoy = Utilities.CreateEntityByName<CFlashbangProjectile>("flashbang_projectile");
                    if (decoy == null)
                    {
                        Server.PrintToConsole("[NadeSystem] decoy CreateEntityByName null");
                        return;
                    }
                    decoy.TeamNum             = teamNum;
                    decoy.Thrower.Raw         = botPawn.EntityHandle.Raw;
                    decoy.OriginalThrower.Raw = botPawn.EntityHandle.Raw;
                    decoy.OwnerEntity.Raw     = botPawn.EntityHandle.Raw;
                    decoy.InitialPosition.X   = origin.X;
                    decoy.InitialPosition.Y   = origin.Y;
                    decoy.InitialPosition.Z   = origin.Z;
                    decoy.InitialVelocity.X   = velocity.X;
                    decoy.InitialVelocity.Y   = velocity.Y;
                    decoy.InitialVelocity.Z   = velocity.Z;
                    decoy.Elasticity          = 0.33f;
                    decoy.Teleport(origin, angles, velocity);
                    decoy.DispatchSpawn();
                    decoy.Teleport(origin, angles, velocity);
                    // Don't detonate
                    StartDecoyFlashLoop(bot, g, decoy, teamNum, angles);
                    if (!ConfirmProjectile(bot, gtype, held, decoy)) return;
                    Server.PrintToConsole(
                        $"[NadeSystem] Replayed [decoy] id={g.Id[..8]}... " +
                        $"bot=[{bot.PlayerName}] " +
                        $"origin=({origin.X:F0},{origin.Y:F0},{origin.Z:F0})");
                    return;
                }

                // ── SMOKE — native CSmokeGrenadeProjectile::Create() ───
                if (gtype == "smoke")
                {
                    var smoke = _smokeCreate.Invoke(
                        origin.Handle,
                        origin.Handle,
                        velocity.Handle,
                        velocity.Handle,
                        botPawn.Handle,
                        itemDef,
                        teamNum);
                    if (smoke == null || !smoke.IsValid)
                    {
                        Server.PrintToConsole("[NadeSystem] smoke native Create returned null");
                        return;
                    }
                    smoke.TeamNum             = teamNum;
                    smoke.Thrower.Raw         = botPawn.EntityHandle.Raw;
                    smoke.OriginalThrower.Raw = botPawn.EntityHandle.Raw;
                    smoke.OwnerEntity.Raw     = botPawn.EntityHandle.Raw;
                    if (!ConfirmProjectile(bot, gtype, held, smoke)) return;
                    Server.PrintToConsole(
                        $"[NadeSystem] Replayed [smoke] id={g.Id[..8]}... " +
                        $"bot=[{bot.PlayerName}] " +
                        $"origin=({origin.X:F0},{origin.Y:F0},{origin.Z:F0}) " +
                        $"vel=({velocity.X:F1},{velocity.Y:F1},{velocity.Z:F1})");
                    return;
                }

                // ── HE — native CHEGrenadeProjectile::Create() ────────
                if (gtype == "he")
                {
                    var he = _heCreate.Invoke(
                        origin.Handle,
                        origin.Handle,
                        velocity.Handle,
                        velocity.Handle,
                        botPawn.Handle,
                        itemDef);
                    if (he == null || !he.IsValid)
                    {
                        Server.PrintToConsole("[NadeSystem] HE native Create returned null");
                        return;
                    }
                    he.TeamNum             = teamNum;
                    he.Thrower.Raw         = botPawn.EntityHandle.Raw;
                    he.OriginalThrower.Raw = botPawn.EntityHandle.Raw;
                    he.OwnerEntity.Raw     = botPawn.EntityHandle.Raw;
                    if (!ConfirmProjectile(bot, gtype, held, he)) return;
                    Server.PrintToConsole(
                        $"[NadeSystem] Replayed [he] id={g.Id[..8]}... " +
                        $"bot=[{bot.PlayerName}] " +
                        $"origin=({origin.X:F0},{origin.Y:F0},{origin.Z:F0}) " +
                        $"vel=({velocity.X:F1},{velocity.Y:F1},{velocity.Z:F1})");
                    return;
                }

                // ── MOLOTOV — native CMolotovProjectile::Create() ─────
                if (gtype is "molotov" or "incgrenade")
                {
                    int molotovItemDef = held != null
                        ? held.As<CCSWeaponBase>().AttributeManager.Item.ItemDefinitionIndex
                        : (teamNum == (int)CsTeam.CounterTerrorist ? 48 : 46);

                    var molotov = _molotovCreate.Invoke(
                        origin.Handle,
                        origin.Handle,
                        velocity.Handle,
                        velocity.Handle,
                        botPawn.Handle,
                        molotovItemDef);
                    if (molotov == null || !molotov.IsValid)
                    {
                        Server.PrintToConsole("[NadeSystem] molotov native Create returned null");
                        return;
                    }
                    molotov.TeamNum             = teamNum;
                    molotov.Thrower.Raw         = botPawn.EntityHandle.Raw;
                    molotov.OriginalThrower.Raw = botPawn.EntityHandle.Raw;
                    molotov.OwnerEntity.Raw     = botPawn.EntityHandle.Raw;
                    if (!ConfirmProjectile(bot, gtype, held, molotov)) return;
                    Server.PrintToConsole(
                        $"[NadeSystem] Replayed [molotov] id={g.Id[..8]}... " +
                        $"bot=[{bot.PlayerName}] " +
                        $"origin=({origin.X:F0},{origin.Y:F0},{origin.Z:F0}) " +
                        $"vel=({velocity.X:F1},{velocity.Y:F1},{velocity.Z:F1})");
                    return;
                }

                Server.PrintToConsole(
                    $"[NadeSystem] Unknown grenadeType '{g.GrenadeType}' for id {g.Id}");
            }
            catch (Exception ex)
            {
                Server.PrintToConsole($"[NadeSystem] SpawnProjectile error: {ex.Message}");
            }
        });
    }

    // Prevent a flashbang from detonating
    // * Recreates a decoy flash projectile until its movement stops
    private void StartDecoyFlashLoop(CCSPlayerController bot, GrenadeData g,
        CFlashbangProjectile flash, int teamNum, QAngle angles)
    {
        AddTimer(1f, () =>
        {
            if (!flash.IsValid) return;

            // Get current position and velocity
            var curPos = flash.AbsOrigin;
            var curVel = flash.AbsVelocity;
            if (curPos == null || curVel == null) return;

            float speed = MathF.Sqrt(curVel.X*curVel.X + curVel.Y*curVel.Y + curVel.Z*curVel.Z);

            // Kill old flash
            flash.AcceptInput("Kill");

            // Stop if velocity is near zero
            if (speed < 5f) return;

            // recreate a new flash with all the current state
            var botPawn = bot.PlayerPawn?.Value;
            if (botPawn == null || !botPawn.IsValid) return;

            var newOrigin = new Vector(curPos.X, curPos.Y, curPos.Z);
            var newVel    = new Vector(curVel.X, curVel.Y, curVel.Z);

            var newFlash = Utilities.CreateEntityByName<CFlashbangProjectile>("flashbang_projectile");
            if (newFlash == null) return;

            newFlash.TeamNum             = (byte)teamNum;
            newFlash.Thrower.Raw         = botPawn.EntityHandle.Raw;
            newFlash.OriginalThrower.Raw = botPawn.EntityHandle.Raw;
            newFlash.OwnerEntity.Raw     = botPawn.EntityHandle.Raw;
            newFlash.Elasticity          = 0.33f;
            newFlash.Teleport(newOrigin, angles, newVel);
            newFlash.DispatchSpawn();
            newFlash.Teleport(newOrigin, angles, newVel);

            // Cycle
            StartDecoyFlashLoop(bot, g, newFlash, teamNum, angles);
        });
    }

}
