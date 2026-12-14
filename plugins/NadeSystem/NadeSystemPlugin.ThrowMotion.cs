using BotControllerApi;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using Vec = System.Numerics.Vector3;

namespace NadeSystem;

public partial class NadeSystemPlugin
{
    private sealed class ThrowMotion
    {
        public required int Slot;
        public required int Team;
        public int Revision, SupportId, ScreenId;
        public bool ExecuteFire, OpeningDamage;
        public required uint Pawn;
        public required uint Weapon;
        public required int PreviousDef;
        public required string Projectile;
        public required float Start;
        public required GrenadeData? Lineup;
        public Action? OnReleased;
        public long Attack;
        public long Move;
        public long Running;
        public bool Turned;
        public float PinnedAt = -1;
        public float ReleasedAt = -1;
        public float Pitch;
        public float Yaw;
        public bool MidPlan;
        public float SpawnedAt = -1;
        public float BestDistance = float.PositiveInfinity;
        public float LastProgressAt;
    }

    private readonly Dictionary<int, ThrowMotion> motions = new();
    private readonly Dictionary<int, float> motionRetryAfter = new();
    private int PendingLineups(int team, string? kind = null)
        => motions.Values.Count(m => m.Team == team && m.Lineup != null && m.SpawnedAt < 0 &&
            (kind == null ? m.Lineup.GrenadeType is "flash" or "he" or "molotov" : m.Lineup.GrenadeType == kind));
    private readonly PluginCapability<IBotControllerApi> motionCapability = new("botcontroller:api");
    private IBotControllerApi? motionApi;
    private int motionWorld;
    private bool motionWorldActive=true;
    private bool traceMotions;
    private readonly HashSet<string> motionDiagnostics = new();
    private bool RejectThrow(CCSPlayerController bot, string reason)
    {
        if (traceMotions && motionDiagnostics.Add(reason))
            Server.PrintToConsole($"[NadeMotion] reject slot={bot.Slot} reason={reason}");
        return false;
    }

    private void TraceMatchThrow(ThrowMotion m, string stage)
    {
        if (traceMotions) Server.PrintToConsole($"[NadeMotion] tick={Server.TickCount} slot={m.Slot} {m.Projectile} lineup={m.Lineup?.Id ?? "feet"} {stage}");
    }

    private void RegisterMatchThrows()
    {
        traceMotions = System.IO.File.Exists(System.IO.Path.Combine(ModuleDirectory, "motion-trace.on"));
        RegisterListener<Listeners.OnTick>(TickMatchThrows);
        RegisterListener<Listeners.OnEntitySpawned>(ObserveMatchProjectile);
        RegisterListener<Listeners.OnMapEnd>(ForgetMotionWorld);
        RegisterListener<Listeners.OnMapStart>(_ => { motionWorld++; motionWorldActive=true; });
        RegisterEventHandler<EventRoundEnd>((e,i) => { ClearMatchThrows(); return HookResult.Continue; });
        RegisterEventHandler<EventRoundStart>((e,i) => { ClearMatchThrows(); return HookResult.Continue; });
    }



    // These recordings could put the simulated
    // hazard back in the user's own lane when started off the mark. Keep
    // the ordinary time budget. If a teammate blocks the mark, holster.
    private static bool NeedsExactStart(string? recording) => recording is
        "64ff687e-a4d2-44d6-b79d-40dd8cb6d40d" or
        "7431b642-dbf5-4228-b5f4-91857ef20ddc";
    private static float StartTolerance(bool competitive,bool cross,string? recording) =>
        cross?15f:competitive && NeedsExactStart(recording)?12f:28f;

    private bool BeginMatchThrow(CCSPlayerController bot, GrenadeData? lineup, Action? onReleased = null)
    {
        if (traceMotions && motionDiagnostics.Add("attempt")) Server.PrintToConsole($"[NadeMotion] candidate slot={bot.Slot}");
        var pawn = bot.PlayerPawn.Value;
        if (!_matchInventory || _roundOver || _botNadesMode == "off" || !bot.IsBot ||
            !bot.PawnIsAlive || bot.HasBeenControlledByPlayerThisRound || pawn?.AbsOrigin == null ||
            pawn.IsDefusing || pawn.WeaponServices?.ActiveWeapon.Value?.DesignerName == "weapon_c4") return RejectThrow(bot,"invalid pawn or objective");
        if (lineup != null && NeedsDust2CtHeHeightCheck(bot,lineup) && !NearDust2HeReleaseHeight(pawn,lineup))
            return RejectThrow(bot,"CT HE release height mismatch");
        if(_competitiveMatch && lineup!=null && lineup.GrenadeType is "he" or "molotov" &&
            (MathF.Abs(pawn.AbsOrigin.Z+64f-lineup.ProjectilePosition.Z)>36f || !ClearFriendlyLanding(bot,lineup)))
            return RejectThrow(bot,"unsafe landing or floor");
        int slot = bot.Slot;
        int version=_competitiveMatch ? ReadOrder(bot.TeamNum,slot) : 0;
        if (version<0)return RejectThrow(bot,"task reserved");
        float now = Server.CurrentTime;
        if (motions.ContainsKey(slot) || motionRetryAfter.GetValueOrDefault(slot) > now ||
            (lineup != null && motions.Values.Any(m => m.Lineup?.Id == lineup.Id))) return RejectThrow(bot,"pending/retry");
        bool isOpeningCrossThrow = lineup != null && !string.IsNullOrEmpty(lineup.TeamTag)
            && _freezeEndTime > 0f && now - _freezeEndTime <= 10f;
        if (lineup != null && (isOpeningCrossThrow
            ? (FiredRecently(bot, 0.9f) || TookDamageRecently(bot, 0.9f) || IsCloseEnemyVisible(bot, pawn, 750f))
            : IsInActiveCombat(bot, pawn))) return RejectThrow(bot, "combat");

        var grenade = HeldGrenade(bot, lineup?.GrenadeType ?? "smoke");
        if (grenade == null) return RejectThrow(bot,"inventory");
        string? projectile = grenade.DesignerName switch {
            "weapon_smokegrenade" => "smokegrenade_projectile",
            "weapon_flashbang" => "flashbang_projectile",
            "weapon_hegrenade" => "hegrenade_projectile",
            "weapon_molotov" or "weapon_incgrenade" => "molotov_projectile",
            _ => null
        };
        if (projectile == null) return RejectThrow(bot,"projectile");
        motionApi ??= motionCapability.Get();
        var api = motionApi;
        if (api == null) return RejectThrow(bot,"capability");
        if (api.IsReplaying(slot)) return RejectThrow(bot,"replay");
        if (api.IsLocked(slot, LockKind.All)) return RejectThrow(bot,"all lock");
        if (api.IsLocked(slot, LockKind.Aim)) return RejectThrow(bot,"aim lock");
        if (api.GetWeaponLock(slot) != LockTarget.None) return RejectThrow(bot,"weapon lock=" + api.GetWeaponLock(slot));
        motionRetryAfter[slot] = now + .8f;
        if (!api.SetReplayPawn(slot,pawn.Handle)) return RejectThrow(bot,"pawn registration failed");
        int old = api.BotActiveWeaponDef(slot);
        int desired = grenade.As<CEconEntity>().AttributeManager.Item.ItemDefinitionIndex;
        if (old <= 0 || old == desired) {
            var sidearm = pawn.WeaponServices?.MyWeapons.Select(w => w.Value).FirstOrDefault(w =>
                w is { IsValid:true } && w.As<CCSWeaponBase>().VData?.GearSlot is
                    gear_slot_t.GEAR_SLOT_RIFLE or gear_slot_t.GEAR_SLOT_PISTOL or gear_slot_t.GEAR_SLOT_KNIFE);
            if (sidearm == null) return RejectThrow(bot,"no holster weapon");
            old = sidearm.As<CEconEntity>().AttributeManager.Item.ItemDefinitionIndex;
        }
        if (!api.SwitchBotWeapon(slot, desired)) {
            return RejectThrow(bot,"switch failed def=" + desired);
        }
        if (!api.Lock(slot, LockKind.All)) {
            if (old > 0) api.SwitchBotWeapon(slot,old);
            return RejectThrow(bot,"lock failed");
        }
        motions[slot] = new ThrowMotion {
            Revision=version,
            OpeningDamage=_competitiveMatch && lineup?.GrenadeType is "he" or "molotov" &&
                _freezeEndTime>0 && now-_freezeEndTime<=12f,
            ExecuteFire=bot.TeamNum==2 && lineup?.GrenadeType=="molotov" && IsInExecuteWindow(2)
                && GetTeamExecuteSite(2) is int site and (1 or 2) && NearestSiteForLanding(lineup.LandingPosition)==site,
            Slot=slot, Team=bot.TeamNum, Pawn=pawn.EntityHandle.Raw, Weapon=grenade.EntityHandle.Raw, Projectile=projectile,
            PreviousDef=old, Start=now, LastProgressAt=now, Lineup=lineup, OnReleased=onReleased
        };
        if(_competitiveMatch && lineup?.GrenadeType=="flash") {
            var roster=Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller").ToList();
            if(WillFlashBlindTeammates(bot,lineup,roster)){
                EndMatchThrow(motions[slot]);return RejectThrow(bot,"unsafe team flash");
            }
            motions[slot].SupportId=SupportRecipient(bot,pawn,lineup,roster,true);
        }
        if(_competitiveMatch && lineup?.GrenadeType=="smoke" && bot.TeamNum==2) {
            var at=lineup.LandingPosition;
            motions[slot].ScreenId=_offerScreen?.Invoke(slot,at.X,at.Y,at.Z)??0;
        }
        TraceMatchThrow(motions[slot], "equip");
        return true;
    }

    private void TickMatchThrows()
    {
        if (!motionWorldActive || motions.Count == 0 || motionApi == null) return;
        float now = Server.CurrentTime;
        foreach (var motion in motions.Values.ToArray()) {
            var bot = Utilities.GetPlayerFromSlot(motion.Slot);
            var pawn = bot?.PlayerPawn.Value;
            if (bot is not { IsBot:true, PawnIsAlive:true, HasBeenControlledByPlayerThisRound:false } ||
                pawn?.AbsOrigin == null || pawn.EntityHandle.Raw != motion.Pawn ||
                _roundOver || !_matchInventory || _botNadesMode == "off" ||
                (motion.SpawnedAt < 0 && now-motion.Start > 3.4f)) {
                EndMatchThrow(motion);
                continue;
            }
            if (_competitiveMatch && motion.ReleasedAt<0 && (bot.TeamNum!=motion.Team ||
                pawn.IsDefusing || (motion.MidPlan && _readyMid?.Invoke(motion.Slot)!=true) || ReadOrder(motion.Team,motion.Slot)!=motion.Revision)) {
                TraceMatchThrow(motion,"superseded");
                EndMatchThrow(motion); continue;
            }
            if (motion.SpawnedAt >= 0) {
                float recovery = motion.MidPlan ? .06f :
                    motion.Lineup != null && IsDust2CrossHe(motion.Lineup) ? 1.7f : .42f;
                if (now-motion.SpawnedAt > recovery) EndMatchThrow(motion);
                continue;
            }
            if (motion.ReleasedAt >= 0) {
                if (now-motion.ReleasedAt < .6f) SetThrowView(pawn,motion.Pitch,motion.Yaw);
                continue;
            }
            // Instant pro-style combat abort: if taking damage or an enemy is close (<750u), holster and fight!
            // Do NOT abort a round-start signature cross smoke/HE (like Dust2 CT Mid Doors HE) just because a distant sniper >900u is briefly visible!
            bool isOpeningCrossThrow = motion.Lineup != null && !string.IsNullOrEmpty(motion.Lineup.TeamTag)
                && _freezeEndTime > 0f && now - _freezeEndTime <= 10f;
            bool closeEnemyVisible = pawn.Bot?.IsEnemyVisible == true && (!isOpeningCrossThrow || IsCloseEnemyVisible(bot, pawn, 750f));
            if (motion.Lineup != null && (closeEnemyVisible || TookDamageRecently(bot, 0.5f))) {
                TraceMatchThrow(motion, "abort-combat");
                EndMatchThrow(motion);
                continue;
            }
            if (pawn.WeaponServices?.ActiveWeapon.Raw != motion.Weapon) {
                if (now-motion.Start > .30f) EndMatchThrow(motion);
                continue;
            }
            var grenade = new CHandle<CBaseCSGrenade>(motion.Weapon).Value;
            if (grenade == null) { EndMatchThrow(motion); continue; }

            var lineup = motion.Lineup;
            var pos = pawn.AbsOrigin;
            float yaw = pawn.EyeAngles.Y;
            float pitch = 82f; // A close underhand toss for a fire at the bot's feet.
            float distance = 0;
            if (lineup != null) {
                var v = lineup.ProjectileVelocity;
                float speedXY = MathF.Max(1, MathF.Sqrt(v.X*v.X + v.Y*v.Y));
                pitch = Math.Clamp(-MathF.Atan2(v.Z, speedXY) * 180f/MathF.PI + 6, -89, 89);
                yaw = MathF.Atan2(v.Y,v.X) * 180f/MathF.PI;
                // The engine releases about 16 units ahead of the eye.
                float dx = lineup.ProjectilePosition.X - 16*v.X/speedXY - pos.X;
                float dy = lineup.ProjectilePosition.Y - 16*v.Y/speedXY - pos.Y;
                distance = MathF.Sqrt(dx*dx+dy*dy);
                if(motion.MidPlan && traceMotions && (Server.TickCount%16)==0)
                    TraceMatchThrow(motion,$"mid trace duck={pawn.Flags&2} dist={distance:F1} pos={pos.X:F0},{pos.Y:F0},{pos.Z:F0} vel={pawn.AbsVelocity.X:F0},{pawn.AbsVelocity.Y:F0}");
                if (distance < motion.BestDistance - 2.5f) {
                    motion.BestDistance = distance;
                    motion.LastProgressAt = now;
                }
                if (motion.MidPlan) {
                    // Stay on the running line. If the partner or the mark has
                    // gone by, drop the job; never reverse or camp on the spot.
                    float elapsed=now-motion.Start;
                    if(dx>4 || elapsed>3.02f || now-motion.LastProgressAt>.29f ||
                       elapsed>.36f && pawn.AbsVelocity.X> -45f && MathF.Abs(pawn.AbsVelocity.Y)<50f ||
                       elapsed>.44f && distance>375f-(elapsed-.44f)*87f) {
                        TraceMatchThrow(motion,"missed moving window");
                        EndMatchThrow(motion);continue;
                    }
                    float facing=pawn.EyeAngles.Y*MathF.PI/180f;
                    float nx=Math.Min(-30,dx), ny=dy;
                    float scale=1f/Math.Max(1,MathF.Sqrt(nx*nx+ny*ny));
                    float fwd=(nx*MathF.Cos(facing)+ny*MathF.Sin(facing))*scale;
                    float left=(-nx*MathF.Sin(facing)+ny*MathF.Cos(facing))*scale;
                    if(motion.Move<=0)motion.Move=motionApi.StartUsercmdMovement(motion.Slot,fwd,left);
                    else motionApi.UpdateUsercmdMovement(motion.Slot,motion.Move,fwd,left);
                } else if (distance > 8) {
                    float facing = pawn.EyeAngles.Y * MathF.PI/180;
                    float fwd = (dx*MathF.Cos(facing) + dy*MathF.Sin(facing))/distance;
                    float left = (-dx*MathF.Sin(facing) + dy*MathF.Cos(facing))/distance;
                    float scale = Math.Clamp(distance / 43, .25f, 1);
                    if (motion.Move <= 0) motion.Move=motionApi.StartUsercmdMovement(motion.Slot, scale*fwd, scale*left);
                    else motionApi.UpdateUsercmdMovement(motion.Slot,motion.Move,scale*fwd,scale*left);
                } else StopMatchMovement(motion);
            }
            motion.Pitch = pitch;
            motion.Yaw = yaw;
            // A view-only Teleport clears FL_ONGROUND until the next physics
            // update. Snapshot movement first or a moving bot never lets go.
            bool onFeet=(pawn.Flags&3)==1;
            // Do not reset the physics contact every frame on the moving
            // approach. That leaves an actor coasting on its original heading.
            if(!motion.MidPlan || !motion.Turned) {
                SetThrowView(pawn,pitch,yaw);
                motion.Turned=true;
            } else {
                var look=pawn.Bot;
                if(look!=null){look.LookPitch=pitch;look.LookYaw=yaw;}
            }
            // The held item and attack input drive the real weapon deploy and pin animation.
            // A freshly equipped item can still be deploying. A held input
            // before the previous action ends is sometimes ignored by CS2.
            if (motion.Attack<=0 && now-motion.Start<.18f)continue;
            // Do not prime damaging utility while still struggling to approach its mark.
            if(motion.Attack<=0 && _competitiveMatch && lineup?.GrenadeType is "he" or "molotov" && distance>(motion.MidPlan?388:47)) {
                if(now-motion.Start>1.85f)EndMatchThrow(motion);
                continue;
            }
            if (motion.Attack <= 0) {
                motion.Attack = motionApi.InjectUsercmd(motion.Slot, lineup == null ? 1UL << 11 : 1UL, 5000);
                if (motion.Attack <= 0) EndMatchThrow(motion);
                continue;
            }
            if (!grenade.PinPulled) continue;
            if (motion.PinnedAt < 0) { motion.PinnedAt = now; TraceMatchThrow(motion, "pin"); }
            if (now-motion.PinnedAt < (motion.MidPlan ? .105f : .24f)) continue;
            bool midDoors = lineup != null && (IsDust2CrossHe(lineup) || NeedsDust2CtHeHeightCheck(bot,lineup));
            float releaseTol = motion.MidPlan ? 74f : StartTolerance(_competitiveMatch,midDoors,lineup?.Id);
            bool damage=_competitiveMatch && lineup?.GrenadeType is "he" or "molotov";
            bool cornerStalledReady = lineup != null && !midDoors && !damage
                && distance <= 82f
                && (now - motion.LastProgressAt >= 0.26f || now - motion.Start >= 1.65f)
                && FlashHasLoS(lineup.ProjectilePosition, pos.X, pos.Y, pos.Z + 58f);
            if (motion.MidPlan && (pos.X > -117 || pawn.AbsVelocity.X > -65 || !onFeet))continue;
            if (distance > releaseTol && !cornerStalledReady) {
                if (now-motion.Start > (motion.MidPlan?3.02f:2.35f)) EndMatchThrow(motion);
                continue;
            }
            if (_competitiveMatch && lineup?.GrenadeType=="flash" &&
                (WillFlashBlindTeammates(bot,lineup,Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller").ToList()) ||
                 motion.SupportId>0 && _supportUpdate?.Invoke(motion.SupportId,0)!=true)) {
                EndMatchThrow(motion); continue;
            }
            if (damage && !midDoors && (MathF.Abs(pos.Z+64f-lineup!.ProjectilePosition.Z)>36f ||
                !FlashHasLoS(lineup.ProjectilePosition,pos.X,pos.Y,pos.Z+60) || !ClearFriendlyLanding(bot,lineup))) {
                TraceMatchThrow(motion,"cancel unsafe floor or teammate");
                EndMatchThrow(motion);continue;
            }
            if (midDoors && !Dust2CrossHeClear(bot, pawn, lineup!, yaw)) {
                // A single frame of unresolved player velocity is not final.
                // Keep the veto, re-test for at most a quarter second.
                if(motion.MidPlan && now-motion.PinnedAt<.49f && now-motion.Start<1.85f)continue;
                TraceMatchThrow(motion,"cancel unsafe mid-doors release");
                EndMatchThrow(motion);
                continue;
            }
            if(!motion.MidPlan)StopMatchMovement(motion);
            else SetThrowView(pawn,pitch,yaw);
            motionApi.CancelUsercmdInjection(motion.Slot,motion.Attack);
            motion.Attack=0;
            motion.ReleasedAt=now;
            TraceMatchThrow(motion, $"release distanceToLineup={distance:F1}");
        }
    }

    private static void SetThrowView(CCSPlayerPawn pawn, float pitch, float yaw)
    {
        var node = pawn.CBodyComponent?.SceneNode;
        var brain = pawn.Bot;
        if (node == null || brain == null) return;
        // Apply the engine's view change, including its authoritative throwing angle.
        // Then straighten the model node without snapping the player's view a second time.
        pawn.Teleport(null, new Vec(pitch, yaw, 0), null);
        var local = node.Rotation;
        local.X = 0;
        local.Z = 0;
        var absolute = node.AbsRotation;
        absolute.X = 0;
        absolute.Z = 0;
        Utilities.SetStateChanged(pawn, "CBaseEntity", "m_CBodyComponent");
        brain.LookPitch = pitch;
        brain.LookYaw = yaw;
        var view = pawn.V_angle;
        view.X = pitch;
        view.Y = yaw;
        var eyes = pawn.EyeAngles;
        eyes.X = pitch;
        eyes.Y = yaw;
        Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_angEyeAngles");
    }

    private bool IsCloseEnemyVisible(CCSPlayerController bot, CCSPlayerPawn pawn, float maxDist)
    {
        var pos = pawn.AbsOrigin;
        if (pos == null) return false;
        foreach (var p in Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller"))
        {
            if (!p.IsValid || !p.PawnIsAlive || p.TeamNum is not (2 or 3) || p.TeamNum == bot.TeamNum) continue;
            if (_competitiveMatch) {
                var info = Report(bot.TeamNum,p);
                if (info.Kind==2 && Dist3D(pos.X,pos.Y,pos.Z,info.X,info.Y,info.Z)<=maxDist) return true;
                continue;
            }
            var ep = GetActiveLivePawn(p)?.AbsOrigin;
            if (ep == null) continue;
            if (Dist3D(pos.X, pos.Y, pos.Z, ep.X, ep.Y, ep.Z) <= maxDist) return true;
        }
        return false;
    }

    private void StopMatchMovement(ThrowMotion motion)
    {
        if (motion.Move <= 0) return;
        motionApi?.CancelUsercmdMovement(motion.Slot,motion.Move);
        motion.Move=0;
    }

    private void ObserveMatchProjectile(CEntityInstance entity)
    {
        if (!motionWorldActive || motions.Count == 0 || !entity.IsValid ||
            !motions.Values.Any(m => m.ReleasedAt >= 0 && m.SpawnedAt < 0 && m.Projectile == entity.DesignerName)) return;
        uint handle=entity.EntityHandle.Raw;
        int world=motionWorld;
        if (!FinishMatchProjectile(handle)) Server.NextFrame(() => {
            if (motionWorldActive && world==motionWorld) FinishMatchProjectile(handle);
        });
    }

    private bool FinishMatchProjectile(uint handle)
    {
        var projectile = new CHandle<CBaseCSGrenadeProjectile>(handle).Value;
        if (projectile?.AbsOrigin == null) return false;
        uint owner = projectile.Thrower.Raw;
        var m = motions.Values.FirstOrDefault(x => x.Pawn == owner && x.ReleasedAt >= 0 &&
            x.SpawnedAt < 0 && x.Projectile == projectile.DesignerName);
        if (m == null) return false;
        m.SpawnedAt = Server.CurrentTime;
        if(m.SupportId>0) _supportUpdate?.Invoke(m.SupportId,(int)projectile.Index);
        if(m.ScreenId>0)_screenUpdate?.Invoke(m.ScreenId,(int)projectile.Index);
        if(m.Lineup!=null)ConfirmLane(m.Team,m.Lineup);
        if(m.ExecuteFire) _executeMollyUsedT=true;
        if (m.Lineup != null) {
            if (m.OpeningDamage) {
                var key=(m.Team,m.Lineup.GrenadeType);
                _earlyDamageByTeam[key]=_earlyDamageByTeam.GetValueOrDefault(key)+1;
            }
            if (IsDust2CrossHe(m.Lineup)) {
                dust2CrossHeReleased=true;
                if(m.MidPlan){StopMatchMovement(m);_updateMid?.Invoke(m.Slot,(int)projectile.Index);}
            }
            GuideToRecordedArc(projectile, m.Lineup);
        }
        if (traceMotions) {
            var p=projectile.AbsOrigin;
            var l=m.Lineup?.LandingPosition;
            TraceMatchThrow(m,$"spawn handle={handle} pos=({p.X:F1},{p.Y:F1},{p.Z:F1}) target=({l?.X:F1},{l?.Y:F1},{l?.Z:F1})");
        }
        m.OnReleased?.Invoke();
        return true;
    }

    private void GuideToRecordedArc(CBaseCSGrenadeProjectile projectile, GrenadeData lineup)
    {
        // Start at the real hand. Approach the recorded arc over its first eight simulation ticks.
        // A real impact always wins; never pull a grenade through an obstacle after it bounces.
        var recorded = lineup.ProjectilePosition;
        var velocity = lineup.ProjectileVelocity;
        var pos = projectile.AbsOrigin!;
        var offset = new Vec(recorded.X-pos.X, recorded.Y-pos.Y, recorded.Z-pos.Z);
        int ticks = offset.Length() > 36f ? 10 : 8;
        var correction = offset / (ticks*Server.TickInterval);
        var recordedVelocity = new Vec(velocity.X,velocity.Y,velocity.Z);
        projectile.Teleport(null,null,recordedVelocity + correction);
        int bounces = projectile.Bounces;
        uint handle = projectile.EntityHandle.Raw;
        int world=motionWorld;
        Server.RunOnTick(Server.TickCount+ticks, () => {
            if (!motionWorldActive || world!=motionWorld) return;
            var current = new CHandle<CBaseCSGrenadeProjectile>(handle).Value;
            if (current is not { IsValid:true } || current.Bounces != bounces) return;
            var v=current.AbsVelocity;
            current.Teleport(null,null,new Vec(v.X,v.Y,v.Z)-correction);
        });
    }

    private void EndMatchThrow(ThrowMotion motion)
    {
        if (motion.SpawnedAt < 0) TraceMatchThrow(motion, $"cancel pinned={motion.PinnedAt>=0} released={motion.ReleasedAt>=0}");
        if(motion.SupportId>0 && motion.SpawnedAt<0)_supportUpdate?.Invoke(motion.SupportId,-1);
        if(motion.ScreenId>0 && motion.SpawnedAt<0)_screenUpdate?.Invoke(motion.ScreenId,-1);
        if(motion.Running>0)motionApi?.CancelUsercmdSuppression(motion.Slot,motion.Running);
        motions.Remove(motion.Slot);
        if(motion.MidPlan && motion.SpawnedAt<0)_updateMid?.Invoke(motion.Slot,-1);
        var bot=Utilities.GetPlayerFromSlot(motion.Slot);
        bool sameBot = bot is { IsBot:true, PawnIsAlive:true, HasBeenControlledByPlayerThisRound:false } &&
            bot.PlayerPawn.Raw == motion.Pawn;
        // Holster first on interruption so canceling a held attack cannot schedule a second throw.
        if (sameBot && motion.PreviousDef > 0 &&
            bot!.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Raw == motion.Weapon)
            motionApi?.SwitchBotWeapon(motion.Slot,motion.PreviousDef);
        if (motion.Attack>0) motionApi?.CancelUsercmdInjection(motion.Slot,motion.Attack);
        StopMatchMovement(motion);
        motionApi?.Unlock(motion.Slot,LockKind.All);
        motionRetryAfter[motion.Slot]=Server.CurrentTime+.8f;
    }

    private void ForgetMotionWorld()
    {
        // The map-end listener runs after the engine starts discarding its entity and clock interfaces.
        motionWorldActive=false;
        motionWorld++;
        motions.Clear();
        motionRetryAfter.Clear();
        motionDiagnostics.Clear();
        motionApi=null;
    }

    private void ClearMatchThrows()
    {
        if (!motionWorldActive) return;
        foreach (var m in motions.Values.ToArray()) EndMatchThrow(m);
        motionRetryAfter.Clear();
    }
}
