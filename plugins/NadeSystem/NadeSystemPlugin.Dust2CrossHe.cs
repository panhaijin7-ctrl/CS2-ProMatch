using System;
using System.Linq;
using System.Collections.Generic;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;

namespace NadeSystem;

public partial class NadeSystemPlugin
{
    private const string CrossingId="9a7eca9e-1bae-4787-929c-96e08e0322f4";
    private Func<int,bool>? _preferMid, _readyMid, _prepareMid;
    private Func<int,int[],int>? _askMid;
    private Action<int,int>? _updateMid;
    private bool _midDone;
    private int _midSlot=-1;
    private float _settle;
    // The match planner is the only caller for this recording in competitive play.
    // An unavailable bridge, a new order, another task or a lost item cancels it.
    private void TryMidOpening(List<CCSPlayerController> all)
    {
        if(_midDone || !_competitiveMatch || !_matchInventory || _observedRound<=0 ||
           _freezeEndTime<=0 || dust2CrossHeReleased || Server.MapName!="de_dust2")return;
        float now=Server.CurrentTime,age=now-_freezeEndTime;
        if(age<.065f)return;
        EnsureMatchCallsBridge();
        void Drop() {
            _midDone=true;
            if(_midSlot>=0)_updateMid?.Invoke(_midSlot,-1);
            _midSlot=-1;
        }
        if(_askMid==null||_readyMid==null||_updateMid==null||age>2.65f ||
           FindMapGrenade(CrossingId,"he") is not {} g || IsOnCooldown(g.Id)) {Drop();return;}
        bool Ready(CCSPlayerController p) => p is {IsValid:true,IsBot:true,PawnIsAlive:true,TeamNum:3,HasBeenControlledByPlayerThisRound:false} &&
            !motions.ContainsKey(p.Slot) && !_replayBots.Contains((uint)p.Index) && HeldGrenade(p,"he")!=null;
        if(_midSlot<0) {
            int slot=_askMid(_observedRound,all.Where(Ready).Select(p=>p.Slot).ToArray());
            if(slot==-2 && age<.70f)return;
            if(slot<0){Drop();return;}
            _midSlot=slot;_settle=now+.085f;
            return;
        }
        if(now<_settle)return;
        var actor=all.FirstOrDefault(p=>p.IsValid && p.Slot==_midSlot);
        if(actor==null || !Ready(actor) || !_readyMid(_midSlot)){Drop();return;}
        var origin=actor.PlayerPawn.Value?.AbsOrigin;
        if(origin==null){Drop();return;}
        // Equip on the approach. Never stop the rest of the team for a mark.
        if(origin.X< -68 || origin.Y is <1940 or >2540){Drop();return;}
        var moving=actor.PlayerPawn.Value!;
        var vel=moving.AbsVelocity;
        // Finish the turn out of the spawn lane before committing. An
        // input while still running down the ramp can freeze the old heading.
        if(origin.X>220 || origin.Y>2320 || vel.X> -85 || Math.Abs(vel.Y)>179 ||
           vel.X*vel.X+vel.Y*vel.Y<148*148 ||
           (moving.Flags&3)!=1 || !NearDust2HeReleaseHeight(moving,g) || !Dust2CrossHeBlastClear(actor,g))return;
        if(_prepareMid?.Invoke(_midSlot)!=true || !TryConditionalReplay(actor,g,all) || !motions.TryGetValue(_midSlot,out var motion)) {Drop();return;}
        motion.MidPlan=true;
        // A native crouch or walk request can outlive the old lineup. Clear
        // only these bot inputs for this short open run and cancel on every exit.
        motion.Running=motionApi?.StartUsercmdSuppression(actor.Slot,(ulong)(PlayerButtons.Duck|PlayerButtons.Speed|PlayerButtons.Jump))??0;
        _midDone=true;
        _midSlot=-1;
    }
    private bool dust2CrossHeReleased;
    private static readonly float[] CrossHeMovementSamples = { 0f, .55f, 1.65f };

    private static bool IsDust2CrossHe(GrenadeData lineup) =>
        Server.MapName == "de_dust2" && lineup.GrenadeType == "he" &&
        lineup.Id.Equals(CrossingId,StringComparison.OrdinalIgnoreCase);

    private static bool NeedsDust2CtHeHeightCheck(CCSPlayerController bot,GrenadeData lineup) =>
        bot.TeamNum == 3 && Server.MapName == "de_dust2" && lineup.GrenadeType == "he" &&
        (lineup.Id.Equals("7bcd2191-ccc4-42d8-af6f-591a1315aeeb",StringComparison.OrdinalIgnoreCase) ||
         lineup.Id.Equals("034175fe-620a-400e-bc8c-76e4f0972cf9",StringComparison.OrdinalIgnoreCase));

    private bool Dust2CrossHeBlastClear(CCSPlayerController bot,GrenadeData lineup)
    {
        var landing=lineup.LandingPosition;
        foreach(var ally in Utilities.GetPlayers()) {
            if(!ally.IsValid || ally.TeamNum!=bot.TeamNum ||
                GetActiveLivePawn(ally) is not {} body || body.AbsOrigin is not {} pos) continue;
            var vel=body.AbsVelocity;
            foreach(float lead in CrossHeMovementSamples) {
                float x=pos.X+lead*vel.X, y=pos.Y+lead*vel.Y, z=pos.Z+38f;
                if(Dist3D(x,y,z,landing.X,landing.Y,landing.Z)>390f) continue;
                if(FlashHasLoS(landing,x,y,z)) return false;
            }
        }
        return true;
    }

    private static bool NearDust2HeReleaseHeight(CCSPlayerPawn pawn,GrenadeData lineup) =>
        pawn.AbsOrigin is {} pos && MathF.Abs(pos.Z+64f-lineup.ProjectilePosition.Z)<=15f;

    private bool Dust2CrossHeClear(CCSPlayerController bot,CCSPlayerPawn pawn,GrenadeData lineup,float yaw)
    {
        var pos=pawn.AbsOrigin!;
        var start=lineup.ProjectilePosition;
        float radians=yaw*MathF.PI/180f;
        float handX=pos.X+16f*MathF.Cos(radians), handY=pos.Y+16f*MathF.Sin(radians);
        if(!NearDust2HeReleaseHeight(pawn,lineup) || !FlashHasLoS(start,handX,handY,pos.Z+64f)) return false;
        var v=lineup.ProjectileVelocity;
        var first=new Vec3 { X=start.X+v.X*.25f,Y=start.Y+v.Y*.25f,Z=start.Z+v.Z*.25f-10f };
        return FlashHasLoS(first,handX,handY,pos.Z+64f) && Dust2CrossHeBlastClear(bot,lineup);
    }
}
