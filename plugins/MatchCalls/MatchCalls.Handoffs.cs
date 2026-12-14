using System;
using System.Linq;
using System.Collections.Generic;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private sealed record Trade(Receipt Order,Member Witness,Point From,uint Seen,float Until);
    private readonly Dictionary<byte,Trade> trades=new();
    private readonly Dictionary<byte,(int Area,float Until)> vacancies=new();
    private float rotationUntil;
    private void OfferTrade(CCSPlayerController witness)
    {
        byte side=witness.TeamNum;
        if(side is not (2 or 3) || betweenRounds || DirectedHold(side) || tradeAfter.GetValueOrDefault(side)>Server.CurrentTime ||
            witness.PlayerPawn.Value?.AbsOrigin==null)return;
        var last=seen.Where(k=>k.Key.Side==side && k.Value.Witness==witness.Slot && Server.CurrentTime-k.Value.Time<=1.15f)
            .OrderByDescending(k=>k.Value.Time).FirstOrDefault();
        if(last.Key.Raw==0)return;
        trades[side]=new(Stamp(side),MemberOf(witness),Position(witness),last.Key.Raw,last.Value.Time+1.5f);
    }
    private void OnPartnerDown(CCSPlayerController victim,int area)
    {
        if(victim.TeamNum!=2 || Rules()?.BombPlanted!=true)OfferTrade(victim);
        if(flashLinks.TryGetValue(victim.Slot,out var f))DropFlash(f,"receiver lost");
        if(victim.TeamNum==2 && !playerDirectedSides.Contains(2) &&
            plans.TryGetValue(2,out var attack) && attack.Phase==0 &&
            attack.Play is Order.DefaultA or Order.DefaultB && MapRoutes() is {} lanes &&
            attack.Roles.TryGetValue(victim.Slot,out var job) && job.Pawn==victim.PlayerPawn.Raw &&
            job.Lane==(attack.FinalB?3:1))
            vacancies[2]=(attack.FinalB?2:1,Server.CurrentTime+5f);
        if(victim.TeamNum!=3 || Rules()?.BombPlanted==true || playerDirectedSides.Contains(3))return;
        if(area is not (1 or 2) && plans.TryGetValue(3,out var def) &&
            def.Roles.TryGetValue(victim.Slot,out var role) && role.Pawn==victim.PlayerPawn.Raw)area=role.B?2:1;
        if(area is 1 or 2)vacancies[3]=(area,Server.CurrentTime+7f);
    }
    private void RunTrades(CCSPlayerController[] players,float now,Navigation nav,CCSGameRules rules)
    {
        if(trades.Count==0)return;
        foreach(var (side,t) in trades.ToArray()) {
            if(side==2 && rules.BombPlanted || !Current(t.Order) || now>=t.Until || !seen.TryGetValue((side,t.Seen),out var sight) ||
                now-sight.Time>1.5f || DirectedHold(side)) {trades.Remove(side);continue;}
            // Move to the teammate's side of the contact, never to a hidden player's live coordinates.
            var friends=players.Where(p=>p.TeamNum==side && p.Slot!=t.Witness.Slot).ToArray();
            int mate=-1;
            if(formations.TryGetValue(side,out var pair) && pair.Until>=now) {
                if(pair.First==t.Witness)mate=pair.Second.Slot;
                else if(pair.Second==t.Witness)mate=pair.First.Slot;
            }
            var a=t.From;
            float dx=sight.At.X-a.X,dy=sight.At.Y-a.Y;
            float len=MathF.Sqrt(dx*dx+dy*dy);
            if(len<1)continue;
            foreach(var p in friends.Where(b=>b.IsBot && !b.PlayerPawn.Value!.InBuyZone &&
                Distance3(Position(b),a)<420*420 && Math.Abs(Position(b).Z-a.Z)<72)
                .OrderBy(b=>b.Slot==mate?0:1).ThenBy(b=>InitiativeRank(b)).ThenBy(b=>Distance3(Position(b),a))) {
                if(p.Slot!=mate && InitiativeRank(p)>=4)continue;
                if(shortMoves.TryGetValue(p.Slot,out var previous) && previous.Kind==Tempo.Regroup)EndShort(p.Slot,true);
                if(!CanBorrow(p,nav))continue;
                var at=Position(p);
                int goal=Intent(p),zone=ZoneAt(a);
                if(goal>0 && zone>0 && goal!=zone || playerDirectedSides.Contains(side) && goal!=zone) continue;
                float sign=(at.X-a.X)*dy-(at.Y-a.Y)*dx>=0?1:-1;
                var shoulder=new Point(a.X+sign*82*dy/len,a.Y-sign*82*dx/len,a.Z);
                if(Distance3(at,shoulder)<72*72 || !ClearLane(at,shoulder) || Obscured(at,shoulder))continue;
                if(!Borrow(p,Tempo.Trade,Math.Min(1.2f,t.Until-now),shoulder))continue;
                CountTeamAction(side,"assist");
                tradeAfter[side]=now+2.8f;
                trades.Remove(side);
                Logger.LogInformation("sync trade team={Team} witness={From} partner={Slot} sightAge={Age:F2}",
                    side,t.Witness.Slot,p.Slot,now-sight.Time);
                break;
            }
        }
    }
    // Reassign the missing lead of a staged play. Do not repurpose a carrier,
    // reroute a fake after it has committed, or rewrite the player's chosen site.
    private void RestoreLead(Plan plan,Navigation nav,float now)
    {
        if(plan.Team!=2 || plan.Phase!=0)return;
        // A carrier no longer owns the contact or fake lead position.
        foreach(var (slot,r) in plan.Roles.Where(k=>k.Value.Lead && Alive(k.Key,k.Value,2))) {
            if(!CarriesC4(Utilities.GetPlayerFromSlot(slot)!))continue;
            r.Lead=false;r.Waiting=false;r.Rally=null;
            if(!Busy(slot)){
                Withdraw(slot,"carrier");
                // The player who recovered the objective cannot keep leading the
                // contact. Use the rear waypoint unless it would pull them back.
                var carrier=Utilities.GetPlayerFromSlot(slot)!;
                int lane=plan.FinalB?3:1;
                r.Job=Duty.Carry;r.Lane=lane;r.Area=plan.FinalB?2:1;r.B=plan.FinalB;
                if(plan.Caller==0 && Layout() is {} floor && !IsTCommittedToSite() && !Fighting(carrier) &&
                    Walk(Position(carrier),floor.Deep[lane-1])<1800)
                    Approach(plan,nav,slot,r,floor.Deep[lane-1]);
                else if(!carrier.PlayerPawn.Value!.InBombZone && !Fighting(carrier))SendSite(plan,nav,slot,r,plan.FinalB);
                if(plan.Caller==0 && nav.IsControlled(slot))aiControlledSlots.Add(slot);
            }
        }
        if(vacancies.TryGetValue(2,out var gap))FillAttackGap(plan,gap,nav,now);
        if((!IsContact(plan.Play) && !IsFake(plan.Play)) ||
            now>=plan.Deadline-3 || (IsFake(plan.Play) && now-plan.Started>10))return;
        var live=plan.Roles.Where(r=>Alive(r.Key,r.Value,2)).ToArray();
        if(live.Any(k=>k.Value.Lead && !CarriesC4(Utilities.GetPlayerFromSlot(k.Key)!)))return;
        var choice=live.Select(k=>Utilities.GetPlayerFromSlot(k.Key)!).Where(p=>!CarriesC4(p) &&
            !Reserved(p.Slot) && Equipped(p) && !Fighting(p) && Present(p) && InitiativeRank(p)<4)
            .OrderBy(InitiativeRank).ThenByDescending(p=>p.PlayerPawn.Value!.Health).FirstOrDefault();
        if(choice==null)return;
        var role=plan.Roles[choice.Slot];
        Withdraw(choice.Slot,"lead replacement");
        role.Waiting=false; role.Rally=null;
        if(IsFake(plan.Play) && MapRoutes() is {} route)
            Approach(plan,nav,choice.Slot,role,plan.FinalB?route.A1:route.B1);
        else SendSite(plan,nav,choice.Slot,role,IsFake(plan.Play)?!plan.FinalB:plan.FinalB);
        role.Lead=nav.IsControlled(choice.Slot);
        role.Job=IsFake(plan.Play)?Duty.Decoy:Duty.Lead;
        role.B=IsFake(plan.Play)?!plan.FinalB:plan.FinalB;
        role.Area=role.B?2:1;role.Lane=role.B?3:1;
        ReportRoles(plan);
        if(!role.Lead)return;
        if(plan.Caller==0)aiControlledSlots.Add(choice.Slot);
        CountTeamAction(2,"replace");
        Logger.LogInformation("sync handoff lead={Slot} play={Play}",choice.Slot,plan.Play);
    }

    private void FillAttackGap(Plan plan,(int Area,float Until) gap,Navigation nav,float now)
    {
        if(now>gap.Until || plan.Caller!=0 || plan.Deadline-now<6 || MapRoutes() is not {} routes ||
            plan.Play is not (Order.DefaultA or Order.DefaultB) || playerDirectedSides.Contains(2)) {
            vacancies.Remove(2);return;
        }
        Point lane=gap.Area==2?routes.B1:routes.A1;
        int id=gap.Area==2?3:1;
        var live=plan.Roles.Where(k=>Alive(k.Key,k.Value,2)).Select(k=>Utilities.GetPlayerFromSlot(k.Key)!).ToArray();
        if(live.Length<3 || live.Count(b=>plan.Roles[b.Slot].Lane==id)>=2){vacancies.Remove(2);return;}
        var next=live.Where(b=>plan.Roles[b.Slot].Lane!=id && !IsOccupied(b) && !Reserved(b.Slot) && Equipped(b) &&
            !Fighting(b) && InitiativeRank(b)<4 && Distance3(Position(b),lane)<1680*1680)
            .OrderBy(b=>Distance3(Position(b),lane)).FirstOrDefault();
        if(next==null)return;
        var job=plan.Roles[next.Slot];
        Withdraw(next.Slot,"default gap");job.Waiting=false;
        bool first=live.Any(b=>plan.Roles[b.Slot].Lane==id && plan.Roles[b.Slot].Job==Duty.Lead);
        job.Lane=id;job.Area=gap.Area;job.B=gap.Area==2;job.Job=first?Duty.Second:Duty.Lead;
        Approach(plan,nav,next.Slot,job,first && Layout() is {} map?map.Rear[id-1]:lane);
        ReportRoles(plan);
        if(!nav.IsControlled(next.Slot))return;
        aiControlledSlots.Add(next.Slot); vacancies.Remove(2); PairStaged(plan);
        CountTeamAction(2,"replace");
        Logger.LogInformation("sync handoff default slot={Slot} site={Site}",next.Slot,gap.Area);
    }

    private int DefendedZone(CCSPlayerController p)
    {
        // An en-route assignment is already a defender. Count each pawn once.
        int site=Intent(p);
        if(site>0)return site;
        if(safeRotates.TryGetValue(p.Slot,out var moving) && moving.Pawn==p.PlayerPawn.Raw)return moving.TargetIsB?2:1;
        if(plans.TryGetValue(3,out var plan) && plan.Roles.TryGetValue(p.Slot,out var role) &&
            role.Pawn==p.PlayerPawn.Raw && !role.Waiting)return role.Area!=0?role.Area:role.B?2:1;
        return ZoneAt(Position(p),p.PlayerPawn.Value?.LastPlaceName);
    }
    private void RestoreCoverage(CCSPlayerController[] players,float now,Navigation nav,CCSGameRules rules)
    {
        if(WatchingDrop){vacancies.Remove(3);return;}
        if(!vacancies.TryGetValue(3,out var vacancy))return;
        if(rules.BombPlanted || now>vacancy.Until || playerDirectedSides.Contains(3) || pending.ContainsKey(3) ||
            plans.TryGetValue(3,out var plan) && (plan.Caller!=0 || plan.Play!=Order.Elastic)){
            vacancies.Remove(3);return;
        }
        if(now<rotationUntil || coverShift!=null || ctIntelRotateState.Until>now ||
            Reports(3,3-vacancy.Area,Corroboration).Length>0 || defenseA is not {} a || defenseB is not {} b)return;
        var defenders=players.Where(p=>p.TeamNum==3 && !Saving(p.Slot)).ToArray();
        if(defenders.Length<3 || defenders.Any(p=>DefendedZone(p)==vacancy.Area)){vacancies.Remove(3);return;}
        int other=defenders.Count(p=>DefendedZone(p)==3-vacancy.Area);
        bool toB=vacancy.Area==2;
        var target=toB?b:a;
        var mover=defenders.Where(p=>IsAvailableBot(p) && !Reserved(p.Slot) && !IsOccupied(p) && !Fighting(p) &&
            !HoldingGrenade(p) && (DefendedZone(p) is 0 or 3 || other>=2) && (!nav.IsControlled(p.Slot)|| aiControlledSlots.Contains(p.Slot)))
            .OrderBy(p=>RosterFor(p.Slot)?.Detail(p.Slot)?.Contains("轮转")==true?0:ProRole(p.Slot)=="awp"?2:1)
            .ThenBy(p=>Distance3(Position(p),target)).FirstOrDefault();
        if(mover==null)return;
        var ids=Sites();int idx=toB?ids.B:ids.A;
        if(idx<0)return;
        Withdraw(mover.Slot,"vacant zone");
        if(!nav.MoveToSite(mover.Slot,idx))return;
        assigned[mover.Slot]=(3,mover.PlayerPawn.Raw,vacancy.Area);
        aiControlledSlots.Add(mover.Slot);
        if(plans.TryGetValue(3,out var ap) && ap.Roles.TryGetValue(mover.Slot,out var role)){
            role.B=toB;role.Waiting=false;role.Area=vacancy.Area;role.Job=Duty.Anchor;role.Rally=null;
            ReportRoles(ap);
        }
        rotationUntil=now+2f;vacancies.Remove(3);
        CountTeamAction(3,"replace");
        Logger.LogInformation("sync handoff defense slot={Slot} area={Site}",mover.Slot,vacancy.Area);
    }
}
