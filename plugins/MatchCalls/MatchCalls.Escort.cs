using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // A time stagger is not an arrival order. If the carrier has overtaken a
    // teammate on the *same* approach, let that teammate catch up once.
    private sealed record CatchUp(Member Carrier,Member Mate,int Site,Point Start,float Until);
    private CatchUp? escortWait;
    private bool escortUsed;
    private float escortReview;
    private void ResetEscort() {
        rally=null;
        EndEscort(false,"改令");escortUsed=false;escortReview=0;
    }
    private void EndEscort(bool rejoin,string why) {
        if(escortWait is not {} job)return;
        escortWait=null;
        int slot=job.Carrier.Slot;
        if(!assigned.TryGetValue(slot,out var old) || old.Team!=2 || old.Pawn!=job.Carrier.Pawn || old.Site!=-1)return;
        assigned.Remove(slot);aiControlledSlots.Remove(slot);
        navigation?.Release(slot);
        if(rejoin && ResolveMember(job.Carrier) is {} p && navigation is {} nav &&
           !betweenRounds && Rules()?.BombPlanted==false && !playerDirectedSides.Contains(2) &&
           !pending.ContainsKey(2) && !IsOccupied(p) && ActiveTargetSiteForTeam(2)==job.Site &&
           CarriesC4(p))RejoinExecute(p,job.Site,nav);
        Logger.LogInformation("read escort release site={Site} slot={Slot} reason={Reason}",job.Site,slot,why);
    }
    // Distances here are only compared after checking the floor and unobstructed lane.
    private static bool CanCatchUp(float gap,float behind,float range,float seconds) =>
        gap is >=95 and <=490 && behind>=75 && range is >420 and <1750 && seconds>=Math.Max(25,range/150+17);
    private bool RunnerAvailable(CCSPlayerController q,int site) =>
        q.TeamNum==2 && q.IsBot && Present(q) && Intent(q)==site && aiControlledSlots.Contains(q.Slot) &&
        !Reserved(q.Slot) && !IsOccupied(q) && !Fighting(q) && !HoldingGrenade(q);
    private void TickEscort(float now,bool urgent,Navigation nav,CCSGameRules game) {
        if(escortWait==null && (escortUsed || now<escortReview))return;
        int site=iglDirectTargetSite.GetValueOrDefault((byte)2);
        float left=game.RoundStartTime+game.RoundTime-now;
        if(urgent || left<24 || game.BombPlanted || site is not (1 or 2) ||
           playerDirectedSides.Contains(2) || pending.ContainsKey(2) || HasHumanPlan(2) ||
           now-lastTExecuteCommitAt>28 || defenseA is not {} a || defenseB is not {} b || Arming()) {
            EndEscort(!game.BombPlanted,"优先目标");return;
        }
        var goal=site==2?b:a;
        if(escortWait is {} w) {
            var carrier=ResolveMember(w.Carrier);var mate=ResolveMember(w.Mate);
            if(carrier==null || !CarriesC4(carrier) || Intent(carrier)!=-1 || w.Site!=site || carrier.PlayerPawn.Value!.InBombZone ||
               IsOccupied(carrier) || HoldingGrenade(carrier) || Fighting(carrier) || !nav.IsControlled(carrier.Slot)) {
                EndEscort(true,"本人状态变化");return;
            }
            if(now>=w.Until || mate==null || !RunnerAvailable(mate,site) || !ClearLane(Position(mate),Position(carrier)) ||
               Walk(Position(carrier),w.Start)>115 || Walk(Position(carrier),goal)<=420) {
                EndEscort(true,"到时或队友脱离");return;
            }
            if(Walk(Position(mate),goal)<=Walk(Position(carrier),goal)+32 ||
               Walk(Position(mate),Position(carrier))<94)EndEscort(true,"队友已跟上");
            return;
        }
        escortReview=now+.28f;
        var team=LivePlayers().Where(p=>p.TeamNum==2 && Present(p)).ToArray();
        if(team.Length<2 || team.FirstOrDefault(CarriesC4) is not {} holder ||
           !RunnerAvailable(holder,site) || holder.PlayerPawn.Value!.InBombZone || !nav.IsControlled(holder.Slot))return;
        var at=Position(holder);float range=Walk(at,goal);
        if(range<=420 || range>=1750)return;
        CCSPlayerController? companion=null;
        float best=999;
        foreach(var q in team) {
            if(q.Slot==holder.Slot)continue;
            var pos=Position(q);float gap=Walk(at,pos),behind=Walk(pos,goal)-range;
            if(gap>615 || !ClearLane(at,pos))continue;
            if(behind<75)return;
            if(gap<best && CanCatchUp(gap,behind,range,left) && RunnerAvailable(q,site) &&
               Equipped(q) && nav.IsControlled(q.Slot)) {best=gap;companion=q;}
        }
        if(companion==null)return;
        nav.Hold(holder.Slot);
        if(!nav.IsControlled(holder.Slot)) {RejoinExecute(holder,site,nav);return;}
        assigned[holder.Slot]=(2,holder.PlayerPawn.Raw,-1);
        escortWait=new(MemberOf(holder),MemberOf(companion),site,at,now+Math.Clamp(best/185f+.22f,.85f,2.65f));
        escortUsed=true;
        Note(2,"队内协同","带包人等接应",ReportName(holder)+" 等 "+ReportName(companion)+" 同路跟上");
        Logger.LogInformation("read escort wait site={Site} slot={Slot} partner={Mate} gap={Gap:F0}",site,holder.Slot,companion.Slot,best);
    }
    // A pickup, a retreat from contact or a short action can end navigation
    // without changing the team order. Check the actual journey, not only Intent.
    private sealed class Rally {
        internal required Member Holder;
        internal int Site,Tries;
        internal float Cooldown,OffAt=-1,Range,Other;
        internal bool Lost;
    }
    private Rally? rally;
    // Moving through mid or across another level is not evidence of a wrong
    // turn. Require sustained progress toward the other end with no comparable
    // progress toward the committed end, well clear of the shared trunk.
    private static bool WrongBranch(float range,float other,float initialRange,float initialOther,float apart) =>
        apart>1500 && range>1220 && range-other>=305 &&
        initialOther-other>145 && initialRange-range<60 &&
        (range-other)-(initialRange-initialOther)>185;
    // Compare against actual same-level paths. The approaches can overlap near
    // spawn and a legal trip through mid can get closer to the other site.
    private static bool NearAttackPath(Court map,int site,Point at,float radius) {
        float r2=radius*radius;
        for(int i=0;i<3;i++) {
            int index=i==2 ? site+3 : 2*(site-1)+i;
            if(index>=map.Trails.Length)continue;
            var path=map.Trails[index];
            for(int j=0;j<path.Length;j++) {
                var v=path[j];
                if(MathF.Abs(at.Z-v.Z)<85 && Distance3(at,v)<=r2)return true;
                if(j==0)continue;
                var u=path[j-1];
                float len=Distance3(u,v);
                if(len<1 || len>340*340 || MathF.Abs(u.Z-v.Z)>95)continue;
                float dx=v.X-u.X,dy=v.Y-u.Y,dz=v.Z-u.Z;
                float t=((at.X-u.X)*dx+(at.Y-u.Y)*dy+(at.Z-u.Z)*dz)/len;
                if(t<=0 || t>=1)continue;
                var projected=new Point(u.X+t*dx,u.Y+t*dy,u.Z+t*dz);
                if(MathF.Abs(at.Z-projected.Z)<85 && Distance3(at,projected)<=r2)return true;
            }
        }
        return false;
    }
    private bool KnownOpposite(int site,Point at,string? place) {
        if(site is not (1 or 2) || IsNukeMap)return false;
        string tag=(place??"").Replace(" ","").ToLowerInvariant();
        if(tag.Contains("mid") || tag.Contains("connector") || tag is "garage" or "highway" or "tspawn")return false;
        int zone=ZoneAt(at,place);
        if(zone==site || zone==3)return false;
        if(zone==3-site)return true;
        return Layout() is {} map && NearAttackPath(map,3-site,at,200) && !NearAttackPath(map,site,at,350);
    }
    private void CheckRally(CCSPlayerController p,Navigation nav,float now,float left) {
        int slot=p.Slot;
        int site=iglDirectTargetSite.GetValueOrDefault((byte)2);
        if(site is not (1 or 2) || site!=ActiveTargetSiteForTeam(2) || !Present(p) ||
           pending.ContainsKey(2) || playerDirectedSides.Contains(2) || HasHumanPlan(2) ||
           DirectedHold(2) || now-lastTExecuteCommitAt is <0 or >48 || left<12 ||
           defenseA is not {} a || defenseB is not {} b) {rally=null;return;}
        var id=MemberOf(p);
        if(rally==null || rally.Holder!=id || rally.Site!=site)
            rally=new(){Holder=id,Site=site,Cooldown=now+.45f};
        var z=rally;
        if(now<z.Cooldown || z.Tries>=2)return;
        var body=p.PlayerPawn.Value!;
        if(Reserved(slot) || IsOccupied(p) || Fighting(p) || HoldingGrenade(p) ||
           body.BlindUntilTime>now || body.InBombZone || footwork.ContainsKey(slot)) {
            z.OffAt=-1;z.Cooldown=now+.48f;return;
        }
        var at=Position(p);
        float range=Walk(at,site==2?b:a),other=Walk(at,site==2?a:b);
        bool lost=!nav.IsControlled(slot);
        if(range<=480 || left<range/175f+7 || !lost && (Intent(p)!=site ||
           !aiControlledSlots.Contains(slot) || IsNukeMap || range-other<45 || range<1220)) {
            z.OffAt=-1;return;
        }
        if(z.OffAt<0 || z.Lost!=lost || now-z.OffAt>2.8f) {
            z.OffAt=now;z.Range=range;z.Other=other;z.Lost=lost;return;
        }
        if(now-z.OffAt<(lost ? .55f : .95f))return;
        if(!lost && (!WrongBranch(range,other,z.Range,z.Other,Walk(a,b)) ||
           !KnownOpposite(site,at,body.LastPlaceName)))return;
        // A long way back via the team's starting area can cost extra time.
        // Do not reroute back through it in a tight finish.
        if(other*other<range*range*.72f && range>1350 && left<range/150f+19f)return;
        // Reuse the existing safe-route planner and never revive stale goals
        // after a fresh call. The holder is the only player affected.
        z.OffAt=-1;z.Tries++;z.Cooldown=now+4.2f;
        ForgetProgress(slot,false);
        bool sent=RejoinExecute(p,site,nav);
        Logger.LogInformation("rally recheck slot={Slot} site={Site} cause={Cause} sent={Sent} try={Try} from={Point}",
            slot,site,lost?"interrupted":"diverging",sent,z.Tries,at);
        if(sent && z.Tries==1 && !lost)
            Note(2,"队内协同","带包人归队",ReportName(p)+" 重新合 "+(site==2?"B":"A"));
    }
}
