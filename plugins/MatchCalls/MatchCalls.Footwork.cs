using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using BotControllerApi;

public sealed partial class MatchCalls
{
    // Only game bots with an active short task may borrow movement input.
    // Never bind a camera or cancel another module's input token.
    private sealed class WalkInput {
        public required Member Who;
        public required IBotControllerApi Api;
        public required Point To;
        public long Token,RunToken;
        public float End, Recheck;
        public bool LeftLadder,SteppedUp;
        public bool Guarding, Waiting, Queue, Crossing, Staging, Stowing, Hill, AvoidReserve, Finishing;
    }
    private readonly Dictionary<int,WalkInput> footwork=new();
    private bool InQueue(int slot)=>footwork.TryGetValue(slot,out var w) && w.Queue;
    private bool OnHill(int slot)=>footwork.TryGetValue(slot,out var w) && w.Hill;
    private void StopStep(int slot) {
        if(!footwork.Remove(slot,out var move))return;
        if(move.RunToken>0)move.Api.CancelUsercmdSuppression(slot,move.RunToken);
        if(move.Token>0)move.Api.CancelUsercmdMovement(slot,move.Token);
    }
    private void WalkNear(CCSPlayerController bot,Point target,float stop,bool waiting) {
        if(!bot.IsBot || !Present(bot) || Math.Abs(Position(bot).Z-target.Z)>67)return;
        int slot=bot.Slot;
        if(footwork.TryGetValue(slot,out var active)){
            if(active.To==target && active.Waiting==waiting && Current(active.Who.Ticket))return;
            StopStep(slot);
        }
        if(!ClearLane(Position(bot),target))return;
        try { intelController??=intelControllerCap.Get(); } catch { return; }
        if(intelController==null || intelController.IsLocked(slot,LockKind.All))return;
        footwork[slot]=new(){Who=MemberOf(bot),To=target,End=stop,Api=intelController,Waiting=waiting};
    }
    // The staged A call waits before CheckTravel is allowed to manage a player.
    // On Nuke, use that interval to make space on the open side of the lobby lip.
    // Waiting remains in force. These short moves never cross the doorway.
    private void SpaceLobbyQueue(CCSPlayerController[] players,bool towardsB) {
        if(towardsB || !IsNukeMap || Layout() is not {} map)return;
        var here=players.Where(p=>waitingWave.ContainsKey(p.Slot) && assigned.ContainsKey(p.Slot) &&
            p.IsBot && !p.HasBeenControlledByPlayerThisRound && Present(p) && !Fighting(p) && !HoldingGrenade(p))
            .Select(p=>(Player:p, At:Position(p)))
            .Where(v=>NukeFork(map,2,v.At) && v.At.X> -625 && v.At.Y is > -1250 and < -1030)
            .OrderBy(v=>v.At.Y).ThenByDescending(v=>v.At.X).ToArray();
        if(here.Length<2)return;
        float now=Server.CurrentTime;
        for(int i=0;i<here.Length;i++){
            var (p,at)=here[i];
            if(!here.Any(v=>v.Player.Slot!=p.Slot && Walk(v.At,at)<82))continue;
            float y=Math.Clamp(at.Y+(i==0?-38:i==here.Length-1?55:0),-1245,-1024);
            var target=new Point(at.X-112,y,-412);
            WalkNear(p,target,now+.85f,true);
            if(footwork.TryGetValue(p.Slot,out var step) && step.To==target)step.Staging=true;
        }
    }
    private void TickFootwork() {
        if(footwork.Count==0)return;
        if(betweenRounds || BotsStopped()){foreach(int slot in footwork.Keys.ToArray())StopStep(slot);return;}
        float now=Server.CurrentTime;
        foreach(var (slot,s) in footwork.ToArray()){
            if(now>=s.End || !Current(s.Who.Ticket) || ResolveMember(s.Who) is not {} p || !IsAvailableBot(p) ||
                p.PlayerPawn.Value is not {IsDefusing:false,EyeAngles:{} look} pawn ||
                (s.Finishing?defuseJob?.Who!=s.Who:Busy(slot)) || !s.Finishing && !s.Guarding && Fighting(p) ||
                HoldingGrenade(p) || DirectedHold(p.TeamNum) ||
                s.Queue && (!walkProgress.ContainsKey(slot) || !assigned.ContainsKey(slot)) ||
                s.Crossing && (pending.ContainsKey(p.TeamNum) || !assigned.ContainsKey(slot) || PendingOtherMove(slot)) ||
                s.Staging && (!waitingWave.ContainsKey(slot) || shortMoves.ContainsKey(slot) || flashLinks.ContainsKey(slot)) ||
                s.Stowing && !Keeping(slot) ||
                s.AvoidReserve && (!MayPassReserve(p,now) || (pawn.Flags&1)==0 || s.Api.IsLocked(slot,LockKind.All)) ||
                s.Hill && (p.TeamNum!=2 || !assigned.ContainsKey(slot) || pending.ContainsKey(2) ||
                    !plans.TryGetValue(2,out var setup) || !setup.Roles.TryGetValue(slot,out var duty) || !duty.OnHill ||
                    !duty.Waiting || setup.Phase!=0 || CarriesC4(p) || pawn.BlindUntilTime>now) ||
                s.Guarding && (!crossfireMoves.TryGetValue(slot,out var post) || post.Who!=s.Who) ||
                s.Waiting && !s.Finishing && !s.Guarding && !s.AvoidReserve && !s.Hill && !s.Stowing && !s.Queue && !s.Staging && !s.Crossing && !InCover(slot) && (!shortMoves.TryGetValue(slot,out var wait) || wait.Kind is not (Tempo.Support or Tempo.Regroup)) ||
                !s.Waiting && (!bypasses.TryGetValue(slot,out var move) || move.Path[move.Index]!=s.To)){
                StopStep(slot);continue;
            }
            var pos=Position(p);
            float dx=s.To.X-pos.X,dy=s.To.Y-pos.Y;
            float d=MathF.Sqrt(dx*dx+dy*dy);
            if(Math.Abs(pos.Z-s.To.Z)>67 || (s.AvoidReserve || s.Finishing) && d<15 || d>(s.AvoidReserve?210:s.Stowing?304:s.Crossing?990:s.Guarding?395:s.Waiting?155:290) ||
                s.Crossing && (d<28 || pos.X< -370 || midCover==null) ||
                now>=s.Recheck && !ClearLane(pos,s.To) ||
                !s.Waiting && (d<30 || CarriesC4(p) && pawn.InBombZone)) {
                StopStep(slot);continue;
            }
            if(now>=s.Recheck)s.Recheck=now+.13f;
            // CS2 forward and left are local to the view, which is still driven by the game.
            float yaw=look.Y*(MathF.PI/180);
            float speed=s.AvoidReserve?1f:s.Hill?(d<14?0:.86f):s.Stowing?Math.Clamp((d-7)/61,0f,1f):s.Crossing ? 1f : s.Waiting ? Math.Clamp((d-9)/69f,0f,.78f) : Math.Clamp(d/95f,.46f,1f);
            float k=speed/Math.Max(1,d);
            float forward=(dx*MathF.Cos(yaw)+dy*MathF.Sin(yaw))*k;
            float left=(-dx*MathF.Sin(yaw)+dy*MathF.Cos(yaw))*k;
            // A movement vector is interpreted vertically on a ladder.
            // Step off once when the current task is a floor-level detour.
            if(!s.LeftLadder && !s.Waiting && IsNukeMap && pawn.MoveType==MoveType_t.MOVETYPE_LADDER &&
               Math.Abs(pos.Z+412)<50 && s.To.Z< -350 && pos.X is >1050 and <1235 &&
               pos.Y is > -505 and < -315 && s.Token>0) {
                s.LeftLadder=true;
                s.Api.InjectUsercmd(slot,(ulong)PlayerButtons.Jump,35);
            }
            if(!s.Waiting && !s.SteppedUp && IsNukeMap && s.To.Y< -810 &&
               pos.X is >1045 and <1188 && pos.Y is < -709 and > -797 &&
               pos.Z is < -390 and > -421 && (pawn.Flags&1)!=0 && s.Token>0) {
                s.SteppedUp=true;
                s.Api.InjectUsercmd(slot,(ulong)PlayerButtons.Jump,50);
            }
            if(s.Token<=0) {
                // The capability keeps a pawn registration across inputs. A
                // round, substitution or takeover may have replaced that pawn.
                if(!s.Api.SetReplayPawn(slot,pawn.Handle)){StopStep(slot);continue;}
                s.Token=s.Api.StartUsercmdMovement(slot,forward,left);
                if(s.Token<=0)StopStep(slot);
                else if(s.Crossing && midCover?.Owner.Slot==slot)
                    s.RunToken=s.Api.StartUsercmdSuppression(slot,(ulong)(PlayerButtons.Duck|PlayerButtons.Speed|PlayerButtons.Jump));
            } else if(!s.Api.UpdateUsercmdMovement(slot,s.Token,forward,left))StopStep(slot);
        }
    }
}
