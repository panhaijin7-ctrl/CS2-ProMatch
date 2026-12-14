using System;
using System.Linq;
using System.Collections.Generic;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // Short-lived team tasks borrow movement only. Preserve a previous site goal,
    // never take control of a user, a takeover, or an unknown navigation owner.
    private readonly record struct Member(Receipt Ticket,uint Controller,uint Pawn)
    {
        public int Slot=>Ticket.Slot;
        public byte Side=>Ticket.Side;
    }
    private Member MemberOf(CCSPlayerController p)=>new(Stamp(p.TeamNum,p.Slot),p.EntityHandle.Raw,p.PlayerPawn.Raw);
    private CCSPlayerController? ResolveMember(Member member)
    {
        if(!Current(member.Ticket))return null;
        var p=Utilities.GetPlayerFromSlot(member.Slot);
        return p is {IsValid:true,PawnIsAlive:true} && p.TeamNum==member.Side && p.EntityHandle.Raw==member.Controller &&
            p.PlayerPawn.Raw==member.Pawn && p.Pawn.Raw==member.Pawn && p.PlayerPawn.Value is
            {IsValid:true,Health:>0,LifeState:0,AbsOrigin:not null} pawn && pawn.Controller.Raw==member.Controller &&
            (!p.IsBot || (IsAvailableBot(p) && !p.HasBeenControlledByPlayerThisRound)) ? p:null;
    }
    private enum Tempo { Regroup, Support, Step, Trade }
    private sealed record ShortMove(Member Who,Tempo Kind,int Site,bool Ai,float Until,Point Start,Member? Mate);
    private readonly Dictionary<int,ShortMove> shortMoves=new();
    private readonly Dictionary<int,float> syncAfter=new();
    private readonly Dictionary<byte,float> tradeAfter=new();
    private readonly Dictionary<byte,float> sharedAfter=new();
    private bool Paired(int slot)=>escortWait?.Carrier.Slot==slot || OnHill(slot) || Climbing(slot) || Keeping(slot) || OnWatch(slot) || shortMoves.ContainsKey(slot) || flashLinks.ContainsKey(slot) || bypasses.ContainsKey(slot) || InCover(slot) || InQueue(slot);
    private bool DirectedHold(byte side)=>manualCalls.TryGetValue(side,out var o) && o is Order.Hold or Order.Save or Order.Follow;
    private bool Present(CCSPlayerController p)=>!p.IsBot || (IsAvailableBot(p) && !p.HasBeenControlledByPlayerThisRound);
    private bool Equipped(CCSPlayerController p)
    {
        var pawn=p.PlayerPawn.Value;
        if(pawn is not {IsValid:true,IsDefusing:false} || pawn.BlindUntilTime>Server.CurrentTime) return false;
        var item=pawn.WeaponServices?.ActiveWeapon.Value;
        return item is {IsValid:true} && item.As<CCSWeaponBase>().VData?.GearSlot is gear_slot_t.GEAR_SLOT_RIFLE or gear_slot_t.GEAR_SLOT_PISTOL;
    }
    private bool IsOccupied(CCSPlayerController p) => Climbing(p.Slot) || Keeping(p.Slot) || OnWatch(p.Slot) || !Present(p) || Busy(p.Slot) || openingMoves.ContainsKey(p.Slot) ||
        safeRotates.ContainsKey(p.Slot) || joining.ContainsKey(p.Slot) || crossfireMoves.ContainsKey(p.Slot) || ctInfoPushSlot==p.Slot ||
        coverShift?.Slot==p.Slot || lurk?.Slot==p.Slot || p.PlayerPawn.Value!.IsDefusing ||
        DirectedHold(p.TeamNum) || pending.ContainsKey(p.TeamNum);
    private int Intent(CCSPlayerController p)=>assigned.TryGetValue(p.Slot,out var goal) &&
        goal.Team==p.TeamNum && goal.Pawn==p.PlayerPawn.Raw ? goal.Site:0;
    private Role? TravelRole(CCSPlayerController p)
    {
        if(!plans.TryGetValue(p.TeamNum,out var plan) || plan.Phase!=0 || !IsAttackPlan(plan.Play) ||
            !plan.Roles.TryGetValue(p.Slot,out var r) || r.Pawn!=p.PlayerPawn.Raw || r.Rally==null || r.Waiting)return null;
        return r;
    }
    private bool CanBorrow(CCSPlayerController p,Navigation nav)
    {
        if(!IsAvailableBot(p) || IsOccupied(p) || CarriesC4(p) || Paired(p.Slot) ||
            waitingWave.ContainsKey(p.Slot) || Fighting(p) || !Equipped(p))return false;
        int site=Intent(p);
        if(site<0 && TravelRole(p)==null || site==0 && nav.IsControlled(p.Slot))return false;
        if(playerDirectedSides.Contains(p.TeamNum) && site==0)return false;
        return true;
    }
    private bool Borrow(CCSPlayerController p,Tempo kind,float seconds,Point? point=null,Member? mate=null)
    {
        if(Nav() is not {} nav || !CanBorrow(p,nav))return false;
        int slot=p.Slot;
        if(point is {} next)nav.Point(slot,next);else nav.Hold(slot);
        if(!nav.IsControlled(slot))return false;
        shortMoves[slot]=new(MemberOf(p),kind,Intent(p),aiControlledSlots.Contains(slot),Server.CurrentTime+seconds,Position(p),mate);
        if(point==null && kind is Tempo.Support or Tempo.Regroup)
            WalkNear(p,Position(p),Server.CurrentTime+seconds,true);
        return true;
    }
    // Hold reissues the bot's current position. Stop accumulated drift by
    // correcting toward the original spot, only within the same clear lane.
    private bool KeepNear(CCSPlayerController p,ShortMove pause)
    {
        if(Nav() is not {} nav || Intent(p)!=pause.Site)return false;
        var at=Position(p);
        float gap=Distance3(at,pause.Start);
        // Once a teammate is waiting, aim the short correction at the
        // original meeting spot. A rolling hold must not drag the wait down a lane.
        if(gap>155*155)return false;
        if(gap>41*41) {
            if(!ClearLane(at,pause.Start))return false;
            nav.Point(p.Slot,pause.Start);
        } else if(!nav.IsControlled(p.Slot))nav.Hold(p.Slot);
        return true;
    }
    private void EndShort(int slot,bool restore)
    {
        if(!shortMoves.Remove(slot,out var move))return;
        StopStep(slot);
        if(Nav() is not {} nav)return;
        var p=ResolveMember(move.Who);
        // Superseding owners cancel us synchronously in Withdraw / NewCall.
        if(!Current(move.Who.Ticket)){ if(betweenRounds || move.Who.Ticket.Round!=iglEpoch)nav.Release(slot); return; }
        if(p!=null && Intent(p)!=move.Site)return;
        nav.Release(slot);
        if(p!=null && restore && move.Site<0 && TravelRole(p)?.Rally is {} waypoint && !IsOccupied(p)) {
            nav.Point(slot,waypoint);
            if(nav.IsControlled(slot))return;
        }
        if(p!=null && restore && move.Site>0 && !IsOccupied(p) && !Fighting(p)) {
            var (a,b)=Sites();
            int index=move.Site==2?b:a;
            if(index>=0 && nav.MoveToSite(slot,index)) {
                assigned[slot]=(p.TeamNum,p.PlayerPawn.Raw,move.Site);
                if(move.Ai)aiControlledSlots.Add(slot);
                return;
            }
        }
        assigned.Remove(slot);aiControlledSlots.Remove(slot);
    }
    private void RevokeCooperation(int slot)
    {
        StopStep(slot);
        if(shortMoves.Remove(slot))navigation?.Release(slot);
        foreach(var link in flashLinks.Values.Where(v=>v.Receiver.Slot==slot || v.Sender.Slot==slot).ToArray())
            DropFlash(link,"withdraw");
        foreach(var action in shortMoves.Values.Where(v=>v.Mate?.Slot==slot).ToArray())EndShort(action.Who.Slot,true);
    }
    private void ClearCooperation(byte? side=null)
    {
        if(side is null or 2)ResetEscort();
        if(side is null or 3)FinishCover("reset",false);
        foreach(var v in shortMoves.Values.Where(x=>side==null||x.Who.Side==side).ToArray())
            EndShort(v.Who.Slot,false);
        foreach(var v in flashLinks.Values.Where(x=>side==null||x.Receiver.Side==side).ToArray())flashLinks.Remove(v.Receiver.Slot);
        if(side==null) {
            syncAfter.Clear(); tradeAfter.Clear(); sharedAfter.Clear(); vacancies.Clear();
            trades.Clear(); formations.Clear(); rotationUntil=0;
        } else {
            formations.Remove(side.Value);trades.Remove(side.Value);vacancies.Remove(side.Value);
        }
    }
    private static bool ClearLane(Point a,Point b)
    {
        if(Math.Abs(a.Z-b.Z)>82f)return false;
        try {
            var hit=Trace.TraceEndShape(new Vector(a.X,a.Y,a.Z+36),new Vector(b.X,b.Y,b.Z+36),
                options:new TraceOptions{InteractsWith=Masks.SolidBrushOnly});
            if(hit.Fraction<.995f)return false;
            foreach(var fire in Utilities.FindAllEntitiesByDesignerName<CInferno>("inferno")){
                if(!fire.IsValid)continue;
                float x=b.X-a.X,y=b.Y-a.Y;
                for(int i=0;i<Math.Min(fire.FireCount,fire.FireIsBurning.Length);i++){
                    if(!fire.FireIsBurning[i])continue;
                    var f=fire.FirePositions[i];
                    float t=Math.Clamp(((f.X-a.X)*x+(f.Y-a.Y)*y)/Math.Max(1,x*x+y*y),0,1);
                    if(Math.Abs(f.Z-a.Z-(b.Z-a.Z)*t)<82f &&
                        MathF.Pow(f.X-a.X-t*x,2)+MathF.Pow(f.Y-a.Y-t*y,2)<90*90)return false;
                }
            }
            return true;
        } catch {return false;}
    }
    private static Point InFront(CCSPlayerController p,float stride=158)
    {
        var a=Position(p);
        float yaw=p.PlayerPawn.Value!.EyeAngles.Y*MathF.PI/180f;
        return new Point(a.X+stride*MathF.Cos(yaw),a.Y+stride*MathF.Sin(yaw),a.Z);
    }
    private static float Pace(CCSPlayerController p)
    {
        var v=p.PlayerPawn.Value!.AbsVelocity;
        return MathF.Sqrt(v.X*v.X+v.Y*v.Y);
    }
    private static bool Along(CCSPlayerController p,Point destination)
    {
        var a=Position(p);
        var v=p.PlayerPawn.Value!.AbsVelocity;
        return ((destination.X-a.X)*v.X+(destination.Y-a.Y)*v.Y)>40f*MathF.Sqrt(a.Distance2(destination));
    }
    private int InitiativeRank(CCSPlayerController p)
    {
        if(CarriesC4(p))return 100;
        if(!p.IsBot)return 1;
        return ProRole(p.Slot) switch {"entry"=>0,"rifle"=>1,"support"=>2,"lurk"=>4,"awp"=>5,_=>2};
    }
    private float Patience(CCSPlayerController p)
    {
        float initiative=RosterFor(p.Slot)?.EntryInitiative?.Invoke(p.Slot)??.5f;
        return Math.Clamp(1.65f-.92f*initiative,.65f,1.55f);
    }
    private void Signal(CCSPlayerController speaker,CCSPlayerController? user,string message)
    {
        if(user is not {IsValid:true,IsBot:false} || user.TeamNum!=speaker.TeamNum)return;
        PromptTo(user,"配合  ·  "+ReportName(speaker),message,message.Contains("闪")?5:3);
        if(Server.CurrentTime<sharedAfter.GetValueOrDefault(user.TeamNum))return;
        sharedAfter[user.TeamNum]=Server.CurrentTime+4;
        user.PrintToChat($"[配合 · {ReportName(speaker)}] {message}");
    }
    private static bool Urgent(CCSGameRules rules) => rules.BombPlanted ?
        LiveBomb() is not {} c4 || c4.C4Blow-Server.CurrentTime<13f : rules.RoundStartTime+rules.RoundTime-Server.CurrentTime<13f;

    private void TickCooperation()
    {
        if(betweenRounds || Rules() is not {FreezePeriod:false,WarmupPeriod:false} rules || Nav() is not {} nav)return;
        if(BotsStopped()){ClearCooperation();return;}
        float now=Server.CurrentTime;
        bool urgent=Urgent(rules);
        TickFlashes(now,urgent);
        foreach(var v in shortMoves.Values.ToArray()) {
            if(v.Kind==Tempo.Support)continue;
            var p=ResolveMember(v.Who);
            var mate=v.Mate is {} key ? ResolveMember(key):null;
            if(p==null || IsOccupied(p) || Fighting(p) || !Equipped(p) || CarriesC4(p)) {
                EndShort(v.Who.Slot,p!=null && !IsOccupied(p) && !CarriesC4(p));continue;
            }
            bool done=urgent || now>=v.Until;
            if(v.Kind==Tempo.Regroup)
                done |= mate==null || IsOccupied(mate) || Distance3(Position(mate),Position(p))>675*675 ||
                    (Equipped(mate) && Distance3(Position(mate),Position(p))<245*245 &&
                        (Pace(mate)>45 || mate.IsBot) && !waitingWave.ContainsKey(mate.Slot));
            if(!done && v.Kind==Tempo.Regroup)done=!KeepNear(p,v);
            if(done)EndShort(p.Slot,true);
        }
        TickWaves(now,urgent,nav,rules);
        TickEscort(now,urgent,nav,rules);
        if(urgent){trades.Clear();return;}
        if(trades.Count==0 && vacancies.Count==0 && now<nextFormation)return;
        var players=LivePlayers().ToArray();
        RunTrades(players,now,nav,rules);
        if(now<nextFormation)return;
        nextFormation=now+.24f;
        RestoreCoverage(players,now,nav,rules);
        if(rules.BombPlanted || now-openingAt>3f) CoordinatePartners(players,now,nav,rules);
    }
    private float nextFormation;
}
