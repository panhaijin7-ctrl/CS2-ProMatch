using System;
using System.Linq;
using System.Collections.Generic;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // This is an intent, never a promise that a specific lineup will happen.
    // Values cross the plugin boundary as primitives, without entity handles.
    // Phase: 1 shaping, 2 go, 3 CT delay, 4 retake, 5 feint, 6 quiet contact.
    public static (int Site,int Phase,int Lead,int Second) UtilityBrief(int slot) {
        var m=activeInstance;
        if(m==null || m.betweenRounds || Utilities.GetPlayerFromSlot(slot) is not {} actor ||
           !IsAvailableBot(actor) || !m.Present(actor) || m.Busy(slot) ||
           actor.TeamNum is not (2 or 3) || m.DirectedHold(actor.TeamNum))return (0,0,-1,-1);
        byte side=actor.TeamNum;
        int lead=-1,second=-1;
        if(m.formations.TryGetValue(side,out var pair) && Server.CurrentTime<=pair.Until) {
            if(m.ResolveMember(pair.First) is {} a)lead=a.Slot;
            if(m.ResolveMember(pair.Second) is {} b)second=b.Slot;
        }
        if(side==3) {
            if(m.iglDirectTargetSite.GetValueOrDefault(side) is 1 or 2 && Rules()?.BombPlanted==true)
                return (m.iglDirectTargetSite[side],4,lead,second);
            int attack=ActiveThreatSiteForCt();
            return (attack,attack==0?0:3,lead,second);
        }
        if(IsExecuteUtilityWindow(2) && m.iglDirectTargetSite.TryGetValue(2,out int goal) && goal is 1 or 2) {
            if(m.plans.TryGetValue(2,out var trailing) && IsFake(trailing.Play) &&
               trailing.Roles.TryGetValue(slot,out var lure) && lure.Lead && lure.Pawn==actor.PlayerPawn.Raw)
                return (3-goal,5,-1,-1);
            return (goal,2,lead,second);
        }
        if(!m.plans.TryGetValue(2,out var plan) || plan.Phase!=0 || !IsAttackPlan(plan.Play) ||
           !plan.Roles.TryGetValue(slot,out var role) || role.Pawn!=actor.PlayerPawn.Raw)return (0,0,lead,second);
        int site=plan.FinalB?2:1;
        if(IsFake(plan.Play) && role.Lead)return (3-site,5,-1,-1);
        if(IsContact(plan.Play))return (site,6,lead,second);
        return (site,1,lead,second);
    }

    // An operator paused to throw has near-zero velocity. Protect the next
    // section of a known team approach, even when it turns around a corner.
    // Never use this path estimate for enemy information or for movement.
    private static bool FireAhead(Point here,Point effect,Point[] trail) {
        if(trail.Length<2 || Distance3(here,effect)>1500f*1500f)return false;
        // An elevated target on a stack of crates can spread to the
        // adjacent floor. An actual upper/lower level stays distinct.
        const float surfaceBand=148,margin=236;
        int first=-1;
        float nearest=285*285;
        for(int i=0;i<trail.Length;i++) {
            if(Math.Abs(trail[i].Z-here.Z)>93)continue;
            float d=Distance3(here,trail[i]);
            if(d<nearest){nearest=d;first=i;}
        }
        if(first<0)return false;
        // Project only onto the forward part of this lane. Include the piece
        // from a player's actual position to the next walkable cell.
        var a=here;
        float left=1250;
        for(int i=first+1;i<trail.Length && left>0;i++) {
            var b=trail[i];
            float len=Walk(a,b);
            if(len>540 || Math.Abs(a.Z-b.Z)>175)break;
            float dx=b.X-a.X,dy=b.Y-a.Y;
            float t=Math.Clamp(((effect.X-a.X)*dx+(effect.Y-a.Y)*dy)/Math.Max(1,dx*dx+dy*dy),
                0f,Math.Min(1,left/Math.Max(1,len)));
            float x=a.X+dx*t-effect.X,y=a.Y+dy*t-effect.Y;
            if(x*x+y*y<margin*margin && Math.Abs(a.Z+(b.Z-a.Z)*t-effect.Z)<surfaceBand)return true;
            a=b;left-=len;
        }
        return false;
    }
    // The approach to the lower vents branches from Tunnels. The outside
    // lane and the ramp trail both miss the east-west passage. Points are
    // successive positions observed in the 5v5 replay, on the vent floor.
    private static readonly Point[] LowerVentWalk={
        new(1184,-1319,-640),new(1017,-1366,-589),new(927,-1377,-608),
        new(804,-1376,-608),new(671,-1431,-608),new(491,-1443,-606)
    };
    private static bool InTeamPath(Court court,int side,int area,int lane,Point here,Point effect) {
        if(area is not (1 or 2))return false;
        // Protect the last approach after native navigation leaves the lane.
        // The team is about to occupy this site, even if somebody is still
        // coming through another entrance and has no longer got a rally.
        var target=area==2?court.B.Center:court.A.Center;
        if(side==2 && target.Distance2(effect)<265*265 && Math.Abs(effect.Z-target.Z)<148 &&
            Distance3(here,target)<=1130*1130 && Math.Abs(here.Z-target.Z)<161)return true;
        if(side==3)return FireAhead(here,effect,court.Trails[area+5]) ||
            FireAhead(here,effect,court.Trails[area+7]);
        if(side!=2)return false;
        if(ReferenceEquals(court,LayoutNuke) && area==2 && here.Y is > -1530 and < -1210 &&
           here.X is >=530 and <=1300 && Math.Abs(here.Z+612)<74 && Math.Abs(effect.Z+608)<92 &&
           effect.X<here.X && FireAhead(here,effect,LowerVentWalk))return true;
        if(lane is >=1 and <=4 && FireAhead(here,effect,court.Trails[lane-1]))return true;
        return FireAhead(here,effect,court.Trails[area+3]) ||
            lane==0 && (FireAhead(here,effect,court.Trails[2*area-2]) || FireAhead(here,effect,court.Trails[2*area-1]));
    }
    public static bool BlocksOwnRoute(int side,float x,float y,float z) {
        if(activeInstance is not {} m || m.betweenRounds || side is not (2 or 3) ||
           Rules() is not {} rules || (side==3)!=rules.BombPlanted || Layout() is not {} court)return false;
        var effect=new Point(x,y,z);
        int goal=ActiveTargetSiteForTeam(side);
        m.plans.TryGetValue((byte)side,out var plan);
        foreach(var ally in LivePlayers()) {
            if(ally.TeamNum!=side || m.Saving(ally.Slot))continue;
            var here=Position(ally);
            if(Distance3(here,effect)>1500*1500)continue;
            int lane=0,area=m.Intent(ally);
            if(area is not (1 or 2))area=goal;
            if(side==2 && plan!=null && plan.Phase==0 && plan.Roles.TryGetValue(ally.Slot,out var role) &&
                role.Pawn==ally.PlayerPawn.Raw && role.Area is 1 or 2) {
                lane=role.Lane;area=role.Area;
            }
            if(InTeamPath(court,side,area,lane,here,effect))return true;
        }
        return false;
    }

    // Let the players on the other lane keep their freedom. Only an announced,
    // matching smoke for this specific order may briefly gate a ready pair.
    private sealed record Screen(int Id,Member Sender,int Site,Point Landing,float Cutoff,int Entity=-1);
    private Screen? screen;
    private int screenSeed;
    private float followAt;
    private int followSlot=-1;
    private void ClearScreen() {screen=null;followAt=0;followSlot=-1;}
    private static bool ScreenCandidate(int site,int intended,float distance,float remaining,bool ready) =>
        site is 1 or 2 && intended==site && distance<=1190 && remaining>19 && ready;
    public static int OfferScreen(int sender,float x,float y,float z) {
        if(activeInstance is not {} m || m.betweenRounds || m.waitingWave.Count==0 || m.screen!=null || m.collection!=null ||
            Rules() is not {BombPlanted:false,FreezePeriod:false} r ||
            !m.formations.TryGetValue(2,out var pair) || m.ResolveMember(pair.First) is not {} first ||
            m.ResolveMember(pair.Second) is not {} second || !m.waitingWave.TryGetValue(first.Slot,out var wave) ||
            !m.waitingWave.ContainsKey(second.Slot) || sender==first.Slot || sender==second.Slot ||
            Utilities.GetPlayerFromSlot(sender) is not {TeamNum:2} owner || !IsAvailableBot(owner) ||
            !m.Present(owner) || m.Busy(sender) || CarriesC4(owner) || m.Fighting(first) || m.Fighting(second))return 0;
        var landing=new Point(x,y,z);
        float now=Server.CurrentTime;
        int site=m.ZoneAt(landing);
        var origin=Position(first);
        if(!ScreenCandidate(site,wave.ToB?2:1,Walk(origin,landing),r.RoundStartTime+r.RoundTime-now,
             now<=wave.Due+.18f && Walk(Position(second),origin)<515 &&
             SharedLevel(origin,Position(second)) && Math.Abs(origin.Z-landing.Z)<245))return 0;
        var ticket=new Screen(++m.screenSeed,m.MemberOf(owner),site,landing,Math.Min(now+3.8f,wave.Due+3.05f));
        m.screen=ticket;
        m.Logger.LogInformation("sync screen reserved id={Id} site={Site} sender={Slot}",ticket.Id,site,sender);
        return ticket.Id;
    }
    public static void ScreenUpdate(int id,int entity) {
        if(activeInstance is not {} m || m.screen is not {} s || id!=s.Id || s.Entity!=-1)return;
        if(entity<=0 || Server.CurrentTime>=s.Cutoff || m.ResolveMember(s.Sender)==null) {
            m.FinishScreen("cancel",false);return;
        }
        m.screen=s with {Entity=entity};
    }
    private void SmokeArrived(int entity,CCSPlayerController? who,Point at) {
        if(entity<=0 || screen is not {} s || entity!=s.Entity || who is not {IsValid:true} ||
           who.EntityHandle.Raw!=s.Sender.Controller || who.PlayerPawn.Raw!=s.Sender.Pawn)return;
        bool ok=Server.CurrentTime<=s.Cutoff && Current(s.Sender.Ticket) && Walk(at,s.Landing)<=260 &&
            Math.Abs(at.Z-s.Landing.Z)<135 && ZoneAt(at)==s.Site;
        FinishScreen(ok?"confirmed":"off course",ok);
    }
    private void FinishScreen(string why,bool ok) {
        if(screen is not {} s)return;
        screen=null;
        if(ok)Note(2,"队内协同",s.Site==1?"A 烟已起":"B 烟已起","前手和跟进分批进点");
        Logger.LogInformation("sync screen end id={Id} reason={Why}",s.Id,why);
    }
    private void CheckScreen(float now,bool urgent,CCSPlayerController? lead,CCSPlayerController? buddy) {
        if(screen is not {} s)return;
        if(urgent || now>=s.Cutoff || !Current(s.Sender.Ticket) || lead==null || buddy==null ||
           !waitingWave.ContainsKey(lead.Slot) || !waitingWave.ContainsKey(buddy.Slot) ||
           Fighting(lead) || Fighting(buddy) || Walk(Position(lead),Position(buddy))>550 ||
           s.Entity<0 && ResolveMember(s.Sender)==null)
            FinishScreen("expired or interrupted",false);
    }

    // The decoy needs an observed response. No access to the opponents'
    // current positions. A timed fallback still exists when they stay quiet.
    private static string? TempoReason(bool fake,float age,int ready,int other,int here,int alive,int foes) {
        if(age<10 || ready<2 || alive<3 || here>=2)return null;
        if(fake && other>=2)return "佯攻侧确认多人，主队已就位";
        if(!fake && other>=2 && age>=13 && here==0)return "另一侧确认多人，利用当前空当";
        if(!fake && age>=16 && ready>=3 && alive>foes && here<=1)return "人数领先，队友已到，集中推进";
        return null;
    }
    private string? ReadTempo(Plan plan,float age) {
        if(plan.Team!=2 || plan.Caller!=0 || age<10 || IsContact(plan.Play) ||
            !IsAttackPlan(plan.Play) || playerDirectedSides.Contains(2) || pending.ContainsKey(2))return null;
        int site=plan.FinalB?2:1;
        var friends=LivePlayers().Where(p=>p.TeamNum==2).ToArray();
        if(friends.Length<3 || !HoldingReserve(plan) && !friends.Any(p=>CarriesC4(p) && p.IsBot && !Fighting(p) && !p.PlayerPawn.Value!.InBuyZone))return null;
        int ready=ReadyToGo(plan);
        var here=ReadBoard(2,Server.CurrentTime).At(site);
        if(here.Burst || here.Near || here.Noise || here.Losses>0)return null;
        return TempoReason(IsFake(plan.Play),age,ready,Reports(2,3-site,Corroboration).Length,
            Reports(2,site,VisualMemory).Length,friends.Length,LivePlayers().Count(p=>p.TeamNum==3));
    }
}
