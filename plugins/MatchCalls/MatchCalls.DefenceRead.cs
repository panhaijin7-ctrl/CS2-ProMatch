using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private readonly record struct DefenceRead(int Site,int Level,string Key);
    private readonly Dictionary<int,Shift> relief=new();
    private float nextDefence, quietReturn, noteVacancy, lastReview;
    private int lastReviewSite;
    private void ClearRelief() {
        relief.Clear();coverShift=null;
        nextDefence=quietReturn=noteVacancy=lastReview=0;lastReviewSite=0;
    }
    private void ResetCalls(){
        ClearRelief();
        ResetEscort();
    }
    private static DefenceRead InterpretDefence(Reading r,int fakesA,int fakesB) {
        if(r.A.Package!=r.B.Package)return new(r.A.Package?1:2,3,"c4");
        if(r.A.Package || r.A.Confirmed && r.B.Confirmed)return new(0,0,"both");
        int area=r.A.Weight>r.B.Weight?1:r.A.Weight<r.B.Weight?2:0;
        if(area==0) {
            if(r.A.Eyes>0 && r.B.Eyes>0)return new(0,0,"both");
            // A sound on the opposite site vetoes gambling on noise alone.
            if(r.A.Eyes>0 && r.A.Losses>0)area=1;
            else if(r.B.Eyes>0 && r.B.Losses>0)area=2;
            else return default;
        }
        var a=r.At(area);var b=r.At(3-area);
        if(a.Confirmed) {
            if(b.Eyes>0)return a.Eyes>=3?new(area,1,"split"):new(0,0,"both");
            return new(area,2,"rush");
        }
        if(b.Eyes>0)return default;
        if(a.Eyes>=1 && (a.Losses>0 || a.Burst))return new(area,1,"under-pressure");
        if(!a.Burst)return default;
        if((area==1?fakesA:fakesB)>=2 && a.Eyes==0 && a.Losses==0)return new(area,0,"possible-fake");
        return new(area,1,"utility-exec");
    }
    private DefenceRead DefenceFor(Reading reading) =>
        InterpretDefence(reading,Misdirections(iglHistory,1),Misdirections(iglHistory,2));
    // A hit on a teammate is not a sighting of the attacker. Only store
    // the teammate's own site, the time and whether other defenders also
    // came under pressure. A player firing into an empty area proves nothing.
    private sealed class SiteFight {
        internal float Hit=-99,Another=-99,Loss=-99,Deep=-99,First=-99,Confirmed=-99,Until=-99;
        internal uint Witness;
        internal void Hurt(float now,uint pawn,bool lost) {
            if(now-Hit<=3 && Witness!=pawn)Another=now;
            Hit=now;Witness=pawn;
            if(lost)Loss=now;
        }
        internal void SawInside(float now) {
            if(now-Deep>.85f)First=now;
            Deep=now;
        }
        internal int Score(float now,Evidence e) {
            bool hit=now-Hit is >=0 and <=4.25f, lost=now-Loss is >=0 and <=5.25f;
            bool inside=now-Deep is >=0 and <=2.25f && e.Eyes>0;
            bool pair=now-Another is >=0 and <=3.25f;
            bool stayed=inside && Deep-First>=.7f;
            bool breach=(inside && (hit || lost || e.Eyes>1 || stayed)) ||
                (hit && (pair || e.Eyes>0 || e.Burst)) || (lost && (e.Eyes>0 || e.Near || e.Burst || e.Noise));
            if(breach) {
                // A count-down anchored to actual observation time. Never
                // refresh indefinitely because we happen to review every tick.
                float proof=Math.Max(Math.Max(Hit,Loss),inside?Deep:-99);
                Confirmed=Math.Max(Confirmed,proof);
                Until=Math.Max(Until,proof+12);
            }
            if(now-Confirmed is >=0 and <=4.5f)return 2;
            if(hit || lost || inside)return 1;
            return 0;
        }
    }
    private readonly SiteFight[] contactOnSite={new(),new(),new()};
    private float nextResponseLog;
    private void ClearSiteFight() {
        contactOnSite[1]=new();contactOnSite[2]=new();nextResponseLog=0;
    }
    private bool InCore(int area,Point at) {
        if(area is not (1 or 2) || (area==2?defenseB:defenseA) is not {} center)return false;
        return Math.Abs(at.Z-center.Z)<=128 && Distance3(at,center)<510*510 &&
            (!IsNukeMap || DeckArea(at,"")==area);
    }
    private void HomeContact(CCSPlayerController p,bool lost) {
        if(p.TeamNum!=3 || betweenRounds || p.PlayerPawn.Value is not {AbsOrigin:{} x} body ||
            Rules() is not {BombPlanted:false,FreezePeriod:false,WarmupPeriod:false})return;
        var at=Point.At(x);
        int area=ZoneAt(at,body.LastPlaceName);
        if(area is not (1 or 2) || !body.InBombZone && !InCore(area,at))return;
        var f=contactOnSite[area];var now=Server.CurrentTime;
        // A lethal hit and the death event can refer to the same life.
        if(lost && f.Witness==p.PlayerPawn.Raw && now-f.Loss is >=0 and <.10f)return;
        if(lost || now-f.Hit>2)
            Logger.LogInformation("site contact area={Area} own={Slot} lost={Lost}",area,p.Slot,lost);
        f.Hurt(now,p.PlayerPawn.Raw,lost);
        lastCtCue=now;
    }
    private void FrontSight(int site,Point at,float now) {
        if(InCore(site,at))contactOnSite[site].SawInside(now);
    }
    private bool StillContested(int area,float now) => area is 1 or 2 &&
        (now<=contactOnSite[area].Until || now-contactOnSite[area].Hit is >=0 and <=4.25f);
    private DefenceRead ReviewFight(Reading board,float now) {
        var plain=DefenceFor(board);
        int a=contactOnSite[1].Score(now,board.A),b=contactOnSite[2].Score(now,board.B);
        if(board.A.Package || board.B.Package)return plain;
        if(a==2 && b==2)return new(0,0,"both");
        int site=a>b?1:b>a?2:0;
        if(site==0)return plain;
        var other=board.At(3-site);
        if(Math.Max(a,b)==2) {
            if(other.Confirmed)return new(0,0,"both");
            // One uncorroborated contact across the map should not trap the rotator.
            return other.Eyes>0 || Math.Min(a,b)>0?new(site,1,"split"):new(site,3,"breach");
        }
        if(plain.Level>=2 || other.Eyes>0 || plain.Key=="both")return plain;
        if(plain.Site==site && plain.Level>0)return plain;
        return new(site,1,"front");
    }
    // On the way is not the same as there. Count an existing order as a
    // commitment only while it still owns an actual navigation task.
    private bool AlreadyHelping(CCSPlayerController p,int site,Point goal,Navigation nav) {
        Point at=Position(p);
        if(Distance3(at,goal)<745*745 && Math.Abs(at.Z-goal.Z)<134 &&
            (!IsNukeMap || ZoneAt(at,p.PlayerPawn.Value?.LastPlaceName)==site))return true;
        return Intent(p)==site && nav.IsControlled(p.Slot);
    }
    private static int UrgentSupport(int alive,int present,int candidates,bool contestedElsewhere,bool witnessedFlag) {
        if(alive<=0 || candidates<=0)return 0;
        int keep=witnessedFlag?0:(alive>=4 || contestedElsewhere?1:0);
        return Math.Clamp(alive-keep-present,0,Math.Min(candidates,2));
    }
    private void DirectDefence(Reading r,float now,int exclude=-1) {
        if(WatchingDrop || betweenRounds || playerDirectedSides.Contains(3) || pending.ContainsKey(3) ||
            HasHumanPlan(3) || DirectedHold(3) || Rules() is not {WarmupPeriod:false,FreezePeriod:false,BombPlanted:false})return;
        var read=ReviewFight(r,now);
        if(read.Key is "breach" or "front" && nextResponseLog<=now) {
            nextResponseLog=now+3;
            Logger.LogInformation("site review area={Area} level={Level} reason={Reason} beforePlant=True",read.Site,read.Level,read.Key);
        }
        // Promote an earlier temporary shift before deciding whether more help is needed.
        if(coverShift is {} tmp && (r.At(tmp.Area).Confirmed || read.Site==tmp.Area && read.Level>=2)) {
            coverShift=null;
            relief[tmp.Slot]=tmp with{Until=now+8};
        }
        if(read.Level==0){
            if(now>=noteVacancy && (read.Key=="possible-fake" || read.Key=="both")) {
                noteVacancy=now+7f;
                string reason=read.Key=="both"?"两侧都有目击，保留原防区":
                    SiteText(read.Site)+"多次先响后转，等目击再增援";
                Note(3,"临场判断","保持分防",reason);
                Logger.LogInformation("read defence hold key={Key} area={Area}",read.Key,read.Site);
            }
            return;
        }
        bool newProof=read.Site!=lastReviewSite || read.Level>rotationStrength;
        if(now<nextDefence && (!newProof || read.Key=="breach" && read.Site==lastReviewSite && rotationStrength==3))return;
        lastReviewSite=read.Site;nextDefence=now+.6f;
        if(read.Level>=2 && read.Key!="breach" && ctIntelRotateState.Site==read.Site && rotationStrength>=read.Level &&
            now<ctIntelRotateState.Until)return;
        if(now<lastReview && read.Level<3)return;
        lastReview=now+.35f;
        TriggerCtEarlyRotate(read.Site==2,read.Key,exclude);
    }
    // Recover staff borrowed for a *confirmed* push once the last report has
    // aged out. Move at most one per review, leaving active tasks untouched.
    private void RecoverRelief(Reading r,float now,CCSGameRules game) {
        if(relief.Count==0)return;
        if(WatchingDrop || game.BombPlanted || playerDirectedSides.Contains(3) || HasHumanPlan(3) ||
           pending.ContainsKey(3) || betweenRounds) {relief.Clear();return;}
        foreach(var (slot,move) in relief.ToArray()){
            var p=Utilities.GetPlayerFromSlot(slot);
            if(p==null || p.TeamNum!=3 || !IsAvailableBot(p) || !Present(p) || p.PlayerPawn.Raw!=move.Pawn ||
                Saving(slot) || plans.TryGetValue(3,out var plan) &&
                (!plan.Roles.TryGetValue(slot,out var role) || role.Pawn!=move.Pawn || role.Area!=move.Area)){
                relief.Remove(slot);continue;
            }
            var here=r.At(move.Area);var opposite=r.At(3-move.Area);
            if(!opposite.Package && (here.Confirmed || here.Eyes>0 || StillContested(move.Area,now) && !opposite.Confirmed)) {
                relief[slot]=move with{Until=now+7f};continue;
            }
            if(now<quietReturn || (now<move.Until || here.Warning) && !opposite.Confirmed ||
               Busy(slot) || Paired(slot) || Fighting(p) || HoldingGrenade(p) ||
               game.RoundStartTime+game.RoundTime-now<12f && !opposite.Confirmed ||
               Nav() is not {} nav || nav.IsControlled(slot) && !aiControlledSlots.Contains(slot))continue;
            if(move.Original==3 && opposite.Confirmed)continue;
            if(!opposite.Confirmed && !LivePlayers().Any(q=>q.TeamNum==3 && q.Slot!=slot &&
                Present(q) && DefendedZone(q)==move.Area))continue;
            relief.Remove(slot);
            ReturnToPost(move,nav,opposite.Confirmed?"另一侧确认来人":"原来一侧已无新信息");
            quietReturn=now+1.35f;
            return;
        }
    }
    private static int Reinforcements(int candidates,bool mobile,int total,int present,int strength,bool split,bool bomb) {
        int available=CoverCount(candidates,bomb,strength,total,mobile);
        if(bomb)return available;
        int target=split?Math.Min(3,total-1):strength==1?Math.Min(3,total-1):Math.Min(4,total-1);
        return Math.Min(available,Math.Max(0,target-present));
    }
}
