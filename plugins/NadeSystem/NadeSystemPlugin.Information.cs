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
    //  Information system: sound events + vision
    // ═══════════════════════════════════════════════════════════

    // * Records Valve's latest audible state for a player
    private HookResult OnPlayerSound(EventPlayerSound @event, GameEventInfo info)
    {
        if (_botNadesMode == "off") return HookResult.Continue;

        if (_competitiveMatch) return HookResult.Continue;
        var player = @event.Userid;
        if (player == null || !player.IsValid || @event.Radius <= 0 || @event.Duration <= 0f)
            return HookResult.Continue;

        var origin = GetActiveLivePawn(player)?.AbsOrigin;
        if (origin == null) return HookResult.Continue;

        float radius = @event.Radius;
        _playerSounds[(uint)player.Index] = new PlayerSoundState(
            origin.X,
            origin.Y,
            origin.Z,
            radius * radius,
            Server.CurrentTime + @event.Duration);
        return HookResult.Continue;
    }

    // * Records recent weapon fire for combat checks
    private HookResult OnWeaponFire(EventWeaponFire @event, GameEventInfo info)
    {
        if (_botNadesMode == "off") return HookResult.Continue;

        var p = @event.Userid;
        if (p != null && p.IsValid)
            _botLastFireTime[(uint)p.Index] = Server.CurrentTime;
        return HookResult.Continue;
    }

    // * Checks whether a listener is inside a player's active sound radius
    private bool TryGetAudibleSound(
        CCSPlayerController player,
        CCSPlayerController listener,
        out PlayerSoundState sound)
    {
        sound = default;
        if (!player.IsValid || !listener.IsValid) return false;

        uint index = (uint)player.Index;
        if (!_playerSounds.TryGetValue(index, out sound)) return false;
        if (Server.CurrentTime > sound.ExpiresAt)
        {
            _playerSounds.Remove(index);
            return false;
        }

        var listenerOrigin = GetActiveLivePawn(listener)?.AbsOrigin;
        if (listenerOrigin == null) return false;

        float dx = listenerOrigin.X - sound.X;
        float dy = listenerOrigin.Y - sound.Y;
        float dz = listenerOrigin.Z - sound.Z;
        return dx * dx + dy * dy + dz * dz <= sound.RadiusSquared;
    }

    private static bool WithinLandingRadius(Vec3 landing, float x, float y, float z, float radius)
    {
        float dx = x - landing.X, dy = y - landing.Y, dz = z - landing.Z;
        return dx * dx + dy * dy + dz * dz <= radius * radius;
    }

    private bool EnemyNearDamageLineup(CCSPlayerController thrower, CCSPlayerController target, Vec3 landing, float radius)
    {
        if (!target.IsValid || target.TeamNum is not (2 or 3) || target.TeamNum == thrower.TeamNum) return false;
        var pawn = GetActiveLivePawn(target);
        if (pawn == null) return false;

        if (_competitiveMatch) {
            var info = Report(thrower.TeamNum,target);
            return info.Kind>0 && WithinLandingRadius(landing,info.X,info.Y,info.Z,radius);
        }
        var current = pawn.AbsOrigin;
        if (current == null || !WithinLandingRadius(landing, current.X, current.Y, current.Z, radius)) return false;
        return true;
    }

    // True if the given enemy currently sees the target via the official spotting system.
    // Reads the TARGET's SpottedByMask and checks the enemy's slot bit.
    // Falls back to FOV + RayTrace if the schema read is unavailable.
    // * Checks official spotting state before using geometric vision
    private bool EnemySeesTarget(CCSPlayerController enemy, CCSPlayerController target)
    {
        if (!enemy.IsValid || !target.IsValid) return false;
        var targetPawn = GetActiveLivePawn(target);
        if (targetPawn == null || !targetPawn.IsValid) return false;

        try
        {
            var spotted = targetPawn.EntitySpottedState;
            if (spotted != null)
            {
                int slot = enemy.Slot; // entity index - 1
                if (slot >= 0)
                {
                    var mask = spotted.SpottedByMask; // uint[2]
                    int word = slot / 32;
                    int bit  = slot % 32;
                    if (word >= 0 && word < mask.Length)
                        return (mask[word] & (1u << bit)) != 0;
                }
            }
        }
        catch { /* fall through to geometric check */ }

        // Fallback: FOV + RayTrace from enemy eyes to target eyes.
        return EnemySeesTargetGeometric(enemy, target);
    }

    // Geometric vision fallback.
    // * Performs a field-of-view and line-of-sight vision check
    private bool EnemySeesTargetGeometric(CCSPlayerController enemy, CCSPlayerController target)
    {
        var ep = GetActiveLivePawn(enemy);
        var tp = GetActiveLivePawn(target);
        if (ep?.AbsOrigin == null || ep.EyeAngles == null) return false;
        if (tp?.AbsOrigin == null) return false;

        float eyeX = ep.AbsOrigin.X, eyeY = ep.AbsOrigin.Y, eyeZ = ep.AbsOrigin.Z + 64f;
        float tx = tp.AbsOrigin.X, ty = tp.AbsOrigin.Y, tz = tp.AbsOrigin.Z + 64f;

        float dx = tx - eyeX, dy = ty - eyeY, dz = tz - eyeZ;
        float dist2 = dx * dx + dy * dy + dz * dz;
        if (dist2 > 1300f * 1300f) return false;

        float eYawRad   =  ep.EyeAngles.Y * MathF.PI / 180f;
        float ePitchRad = -ep.EyeAngles.X * MathF.PI / 180f;
        float fwdX = MathF.Cos(ePitchRad) * MathF.Cos(eYawRad);
        float fwdY = MathF.Cos(ePitchRad) * MathF.Sin(eYawRad);
        float fwdZ = MathF.Sin(ePitchRad);

        float yawToT   = MathF.Atan2(dy, dx);
        float eyeYaw   = MathF.Atan2(fwdY, fwdX);
        float deltaYaw = MathF.Abs(MathF.Atan2(MathF.Sin(yawToT - eyeYaw),
                                               MathF.Cos(yawToT - eyeYaw)));
        float pitchToT = MathF.Atan2(dz, MathF.Sqrt(dx * dx + dy * dy));
        float eyePitch = MathF.Atan2(fwdZ, MathF.Sqrt(fwdX * fwdX + fwdY * fwdY));
        float deltaPitch = MathF.Abs(pitchToT - eyePitch);
        if (deltaYaw <= 0.927f && deltaPitch <= MathF.PI / 4f) // Horizontal FOV 106° // Vertical FOV 90°
        {
            var tEye = new Vec3 { X = tx, Y = ty, Z = tz };
            return FlashHasLoS(tEye, eyeX, eyeY, eyeZ);
        }
        return false;
    }

    // General-purpose: does `enemy` have information (vision or sound) on `target`?
    // * Combines sound and vision into an enemy information check
    private bool HasInformationOn(CCSPlayerController enemy, CCSPlayerController target)
    {
        if (_competitiveMatch) return Report(enemy.TeamNum,target).Kind>0;
        if (TryGetAudibleSound(target, enemy, out _)) return true;
        if (EnemySeesTarget(enemy, target)) return true;
        return false;
    }

    // Team-shared fog-of-war info: true if ANY alive teammate on `teamNum` has heard or spotted `target`.
    private bool TeamHasInformationOn(int teamNum, CCSPlayerController target, List<CCSPlayerController> allControllers)
    {
        if (_competitiveMatch) return Report(teamNum,target).Kind>0;
        foreach (var mate in allControllers)
        {
            if (!mate.IsValid || !mate.PawnIsAlive || mate.TeamNum != teamNum) continue;
            if (HasInformationOn(mate, target)) return true;
        }
        return false;
    }

    // A low crate can hide the nominal center from a ray while a teammate
    // walks around it. Check the whole motion segment, on this floor only.
    private static bool CrossesFriendlyFire(float x,float y,float z,float vx,float vy) {
        // A crate lip or the last step down to B is not a separate floor.
        // The replay is 130 units above the thrower's feet. Flames spread
        // to the floor below the lip. Keep genuine decks independent.
        if(Math.Abs(z)>148f)return false;
        float t=Math.Clamp(-(x*vx+y*vy)/Math.Max(1f,vx*vx+vy*vy),0f,1.7f);
        x+=vx*t;y+=vy*t;
        return x*x+y*y<=325f*325f;
    }
    // Match lineups can be cancelled after selection. Check the friendly
    // roster both before the animation and at release, including the sender.
    private bool ClearFriendlyLanding(CCSPlayerController owner,GrenadeData g)
    {
        if(g.GrenadeType is not ("he" or "molotov"))return true;
        if(IsDust2CrossHe(g) || NeedsDust2CtHeHeightCheck(owner,g))
            return Dust2CrossHeBlastClear(owner,g);
        var end=g.LandingPosition;
        bool fire=g.GrenadeType=="molotov";
        if(fire && _competitiveMatch && WouldBlockRoute(owner.TeamNum,end))return false;
        if(fire && _competitiveMatch && owner.TeamNum==3) {
            var bomb=Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4")
                .FirstOrDefault(b=>b.IsValid && b.BombTicking && !b.BombDefused);
            if(bomb?.AbsOrigin is {} goal && Math.Abs(end.Z-goal.Z)<125 &&
                Dist3D(end.X,end.Y,end.Z,goal.X,goal.Y,goal.Z)<365f)return false;
        }
        float radius=fire?230f:345f;
        var test=fire ? new Vec3{X=end.X,Y=end.Y,Z=end.Z+16f} : end;
        foreach(var mate in Utilities.GetPlayers()) {
            if(!mate.IsValid || mate.TeamNum!=owner.TeamNum || GetActiveLivePawn(mate) is not {} body ||
                body.AbsOrigin is not {} here)continue;
            var v=body.AbsVelocity;
            if(fire && _competitiveMatch && CrossesFriendlyFire(here.X-end.X,here.Y-end.Y,here.Z-end.Z,v.X,v.Y))return false;
            foreach(float lead in CrossHeMovementSamples) {
                float x=here.X+lead*v.X,y=here.Y+lead*v.Y,z=here.Z+36f;
                if(Math.Abs(z-test.Z)>(fire?108f:radius) || Dist3D(test.X,test.Y,test.Z,x,y,z)>radius)continue;
                if(FlashHasLoS(test,x,y,z))return false;
            }
        }
        return true;
    }

    // Pro anti-teamflash check: never throw a flash that will full-blind a human teammate or nearby entry bot!
    private bool WillFlashBlindTeammates(CCSPlayerController thrower, GrenadeData g, List<CCSPlayerController> allControllers)
    {
        float lx = g.LandingPosition.X, ly = g.LandingPosition.Y, lz = g.LandingPosition.Z;
        foreach (var mate in allControllers)
        {
            if (!mate.IsValid || mate.Slot == thrower.Slot || mate.TeamNum != thrower.TeamNum) continue;
            var mp = GetActiveLivePawn(mate);
            if (mp?.AbsOrigin == null || mp.EyeAngles == null) continue;

            float eyeX = mp.AbsOrigin.X, eyeY = mp.AbsOrigin.Y, eyeZ = mp.AbsOrigin.Z + 64f;
            float dx = lx - eyeX, dy = ly - eyeY, dz = lz - eyeZ;
            float dist2 = dx * dx + dy * dy + dz * dz;
            bool isHuman = !mate.IsBot || mate.HasBeenControlledByPlayerThisRound;
            float maxDist = isHuman ? 950f : 650f;
            if (dist2 > maxDist * maxDist) continue;

            float yawToFlash = MathF.Atan2(dy, dx) * 180f / MathF.PI;
            float deltaYaw = MathF.Abs(((yawToFlash - mp.EyeAngles.Y + 540f) % 360f) - 180f);
            float maxCone = isHuman ? 58f : 50f;
            if (deltaYaw > maxCone) continue;

            if (FlashHasLoS(g.LandingPosition, eyeX, eyeY, eyeZ))
                return true;
        }
        return false;
    }

    // Recently fired（used to suppress grenades right after shooting）
    // * Checks whether a player fired within the requested interval
    private bool FiredRecently(CCSPlayerController player, float seconds)
    {
        if (_botLastFireTime.TryGetValue((uint)player.Index, out float t))
            return Server.CurrentTime - t < seconds;
        return false;
    }

    private bool TookDamageRecently(CCSPlayerController player, float seconds)
    {
        if (_botLastHurtTime.TryGetValue((uint)player.Index, out float t))
            return Server.CurrentTime - t < seconds;
        return false;
    }

    // Pro/human combat discipline: never pull out a grenade when visibly engaged, shooting, or taking fire.
    private bool IsInActiveCombat(CCSPlayerController bot, CCSPlayerPawn pawn,
        List<CCSPlayerController>? allControllers = null)
    {
        if (pawn.Bot?.IsEnemyVisible == true) return true;
        if (FiredRecently(bot, 1.8f)) return true;
        if (TookDamageRecently(bot, 2.0f)) return true;
        if (allControllers != null && pawn.AbsOrigin != null)
        {
            var botEye = new Vec3
            {
                X = pawn.AbsOrigin.X,
                Y = pawn.AbsOrigin.Y,
                Z = pawn.AbsOrigin.Z + 64f
            };
            foreach (var other in allControllers)
            {
                if (!other.IsValid || other.TeamNum is not (2 or 3) || other.TeamNum == bot.TeamNum) continue;
                if (_competitiveMatch) {
                    var info=Report(bot.TeamNum,other);
                    if(info.Kind>0 && WithinLandingRadius(botEye,info.X,info.Y,info.Z+64f,480f)) return true;
                    continue;
                }
                var ep = GetActiveLivePawn(other);
                if (ep?.AbsOrigin == null) continue;
                float dist = Dist3D(botEye.X, botEye.Y, botEye.Z, ep.AbsOrigin.X, ep.AbsOrigin.Y, ep.AbsOrigin.Z + 64f);
                if (dist <= 480f && FlashHasLoS(botEye, ep.AbsOrigin.X, ep.AbsOrigin.Y, ep.AbsOrigin.Z + 64f))
                    return true;
            }
        }
        return false;
    }

}
