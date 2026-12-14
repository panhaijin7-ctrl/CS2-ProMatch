using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private static void SetPost(Role role,int area,Duty job,Point? rally=null) {
        role.B=area==2;role.Area=area;role.Job=job;role.Rally=rally;
        role.Waiting=false;role.ArrivalHandled=false;role.NextCheck=0;
    }
    private void UpdateDefense(Plan plan,Navigation nav,float now) {
        if(Rules()?.BombPlanted==true || Layout() is not {} court || BotsStopped())return;
        foreach(var (slot,role) in plan.Roles) {
            if(role.ArrivalHandled || role.Rally is not {} goal || !Alive(slot,role,3))continue;
            var bot=Utilities.GetPlayerFromSlot(slot)!;
            if(Reserved(slot) || bypasses.ContainsKey(slot) || coverShift?.Slot==slot || !Present(bot))continue;
            float d=Distance3(Position(bot),goal);
            if(!nav.IsControlled(slot) || d<=105*105 || Fighting(bot) || now-plan.Started>26 && now>=role.NextCheck) {
                // Hand over only our own staging goal. The bot is free to defend locally.
                if(Intent(bot)==-1){
                    nav.Release(slot);assigned.Remove(slot);aiControlledSlots.Remove(slot);
                }
                role.ArrivalHandled=true;
            }
        }
        RepairCoverage(plan,nav,now,court);
        if(plan.Play!=Order.Elastic || plan.HumanCovered || now-plan.Started is <1.2f or >10f ||
            plan.Roles.Count!=4 || coverShift!=null || ctIntelRotateState.Until>now || now-lastCtCue<2f)return;
        var player=LivePlayers().FirstOrDefault(p=>p.TeamNum==3 && !p.IsBot && !p.ControllingBot);
        if(player==null || !startPositions.TryGetValue(player.Slot,out var s) || s.Pawn!=player.PlayerPawn.Raw)return;
        var here=Position(player);
        if(Distance3(here,s.Origin)<265*265)return;
        var pivot=court.Pivot;
        float ca=Flat(here,court.A.Center),cb=Flat(here,court.B.Center),mid=Flat(here,pivot);
        int fill=mid<325 && Math.Abs(here.Z-pivot.Z)<100?3:
            Math.Abs(ca-cb)>=310 && Math.Min(ca,cb)<1050?(ca<cb?1:2):0;
        if(fill==0)return;
        var live=plan.Roles.Where(k=>Alive(k.Key,k.Value,3)).ToArray();
        if(live.Length!=4)return;
        int missing=live.Count(v=>v.Value.Area==1)<2?1:2;
        if(fill==missing){plan.HumanCovered=true;return;}
        var change=live.FirstOrDefault(v=>v.Value.Area==fill && v.Value.Job!=Duty.Anchor);
        if(change.Value==null)return;
        var mate=Utilities.GetPlayerFromSlot(change.Key)!;
        if(!Present(mate)||Reserved(change.Key)||Fighting(mate)||HoldingGrenade(mate))return;
        Point target=(missing==2?court.B:court.A).Guard;
        Withdraw(change.Key,"human coverage");
        SetPost(change.Value,missing,Duty.Cover,target);
        Approach(plan,nav,change.Key,change.Value,target);
        if(plan.Caller==0)aiControlledSlots.Add(change.Key);
        plan.HumanCovered=true;
        ReportRoles(plan);
        Logger.LogInformation("formation human area={Area} bot={Slot} fills={Site}",fill,change.Key,missing);
    }
    // Count friendly bodies on the actual floor. A posted name or a teammate
    // underneath the site does not hold that zone. The pivot can roam.
    private static bool Covers(Point at,Point site,Point guard) {
        if(Math.Abs(at.Z-site.Z)>175)return false;
        return Distance3(at,site)<=720*720 || Distance3(at,guard)<=395*395;
    }
    private void RepairCoverage(Plan plan,Navigation nav,float now,Court court) {
        if(WatchingDrop)return;
        if(plan.Caller!=0 || playerDirectedSides.Contains(3) || plan.Play is not (Order.Elastic or Order.RetakeA or Order.RetakeB) ||
            now-plan.Started<15 || now<plan.AuditAt || Rules() is not {BombPlanted:false} rules)return;
        plan.AuditAt=now+.65f;
        if(now<ctIntelRotateState.Until || coverShift!=null || ctInfoPushSlot>=0 ||
            pending.ContainsKey(3) || Urgent(rules)) { Array.Clear(plan.GapSince);return; }
        var team=LivePlayers().Where(p=>p.TeamNum==3 && Present(p)).ToArray();
        if(team.Length<3 || team.Any(p=>p.IsBot && Busy(p.Slot))){Array.Clear(plan.GapSince);return;}
        for(int area=1;area<=2;area++){
            var goal=area==1?court.A:court.B;
            var other=area==1?court.B:court.A;
            // A footstep at mid used to postpone this check for the entire
            // team. Only a confirmed hit on the other site should waive cover.
            if(now<plan.ReturnAfter[area] || StillContested(3-area,now) || Strength(Reports(3,3-area,VisualMemory))>=2 ||
               team.Any(p=>Covers(Position(p),goal.Center,goal.Guard))) {
                plan.GapSince[area]=0;continue;
            }
            if(plan.GapSince[area]==0){plan.GapSince[area]=now;continue;}
            if(now-plan.GapSince[area]<3.2f)continue;
            var options=team.Where(p=>plan.Roles.TryGetValue(p.Slot,out var r) &&
                r.Pawn==p.PlayerPawn.Raw && r.Area==area).ToArray();
            if(options.Any(p=>Intent(p)==area || Intent(p)<0 && !plan.Roles[p.Slot].ArrivalHandled))continue;
            var back=options.Where(p=>IsAvailableBot(p) && Intent(p)==0 && !IsOccupied(p) && !Reserved(p.Slot) &&
                !Fighting(p) && !HoldingGrenade(p) && !nav.IsControlled(p.Slot) &&
                (!Covers(Position(p),other.Center,other.Guard) ||
                    team.Any(q=>q.Slot!=p.Slot && Covers(Position(q),other.Center,other.Guard))))
                .OrderBy(p=>Distance3(Position(p),goal.Guard)).FirstOrDefault();
            if(back==null)continue;
            var role=plan.Roles[back.Slot];
            Withdraw(back.Slot,"unguarded");
            SetPost(role,area,role.Job,goal.Guard);
            Approach(plan,nav,back.Slot,role,goal.Guard);
            plan.GapSince[area]=0;plan.ReturnAfter[area]=now+18f;
            if(!nav.IsControlled(back.Slot)){assigned.Remove(back.Slot);role.ArrivalHandled=true;continue;}
            role.NextCheck=now+9f;
            aiControlledSlots.Add(back.Slot);
            Track(3,"本地战术",area==1?"补 A 区":"补 B 区","防区持续空置，调回原防守队员",1);
            Logger.LogInformation("formation restore area={Area} slot={Slot}",area,back.Slot);
            return;
        }
    }
    // For calls without a prepared shape, use a physical half only as a
    // coverage estimate. Never turn this estimate into a reported contact.
    private int BaseArea(CCSPlayerController p,Plan? plan,Point a,Point b) {
        if(plan!=null && plan.Roles.TryGetValue(p.Slot,out var r) && r.Pawn==p.PlayerPawn.Raw &&
            r.Area is >=1 and <=3)return r.Area;
        return Distance3(Position(p),a)<Distance3(Position(p),b)?1:2;
    }
    private static int CoverCount(int n,bool c4,int strength,int sideCount,bool hasMobile) {
        if(n<1)return 0;
        if(c4 && sideCount<=3)return n;
        int free=Math.Max(hasMobile?1:0,n-1);
        return Math.Min(n,Math.Min(strength==1?1:2,free));
    }
}
