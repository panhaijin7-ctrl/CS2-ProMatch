using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // Public outcomes, the kill feed, and CT-confirmed sightings only. No T
    // inventory snapshots, balance, bot calls, buys or current positions.
    private enum MidRead { Pistol, Light, Unknown, Funded, PossibleCarry }
    private sealed class CrossEvidence {
        public readonly HashSet<uint> Exposed=new(), Rifles=new(), Scopes=new(), Fallen=new();
        public void Saw(uint controller,string? label) {
            if(controller==0 || Fallen.Contains(controller) || label==null)return;
            var item=label.StartsWith("weapon_",StringComparison.Ordinal)?label[7..]:label;
            if(item is "awp" or "ssg08" or "scar20" or "g3sg1")Scopes.Add(controller);
            if(item is "awp" or "ak47" or "m4a1" or "m4a1_silencer" or "aug" or "sg556" or "scar20" or "g3sg1")
                Rifles.Add(controller);
            if(Scopes.Contains(controller) || Rifles.Contains(controller) ||
               item is "deagle" or "glock" or "tec9" or "p250" or "mac10" or "famas" or "galilar" or "mp9")
                Exposed.Add(controller);
        }
        public void Lost(uint who) {Fallen.Add(who);Scopes.Remove(who);}
    }
    private CrossEvidence crossEvidence=new();
    private int dustRound;
    private MidRead midRead;
    private bool midAsked;
    private static MidRead ReadMid(bool pistol,bool overtime,bool prior,bool previousPistol,bool won,
        int streak,bool planted,int spotted,int longBuys,int survivorsWithScope) {
        if(pistol)return MidRead.Pistol;
        if(overtime)return MidRead.Funded;
        if(!prior)return MidRead.Unknown;
        if(survivorsWithScope>0)return MidRead.PossibleCarry;
        if(previousPistol)return won||planted?MidRead.Unknown:MidRead.Light;
        if(won)return MidRead.Funded;
        // Spending after a loss and saving after a loss imply different
        // next buys. A streak alone does not prove a force or an eco.
        if(longBuys>=2 && !planted && streak==1)return MidRead.Light;
        if(streak>=2 && (planted || spotted>=2 && longBuys==0))return MidRead.Funded;
        return MidRead.Unknown;
    }
    private static string ReadLabel(MidRead read)=>read switch {
        MidRead.Pistol=>"手枪局",MidRead.Light=>"对面可能轻起",MidRead.Funded=>"对面可能有钱起狙",
        MidRead.PossibleCarry=>"上局见狙，可能保下",_=>"对面装备未明"
    };
    private void StartDustRead(int played,int regular,bool half,bool ot,bool hasHalf) {
        var last=iglHistory.LastOrDefault();
        bool prior=dustRound==played && played!=0 && !half && !ot && last?.Round==played;
        int streak=prior?iglHistory.AsEnumerable().Reverse().TakeWhile(v=>v.Winner==last!.Winner).Count():0;
        midRead=ReadMid(played==0||half,ot,prior,played==1 || hasHalf && regular>1 && played==regular/2+1,
            last?.Winner=="T",streak,last?.PlantSite is "A" or "B",
            crossEvidence.Exposed.Count,crossEvidence.Rifles.Count,crossEvidence.Scopes.Count);
        dustRound=Server.MapName=="de_dust2"?played+1:0;
        if(dustRound!=0)Logger.LogInformation("mid read round={Round} band={Band} prior={Prior} weaponsSeen={Seen} primarySeen={Primary} survivingScopes={Carry} streak={Run}",
            dustRound,midRead,prior,prior?crossEvidence.Exposed.Count:0,prior?crossEvidence.Rifles.Count:0,prior?crossEvidence.Scopes.Count:0,streak);
        crossEvidence=new();midAsked=false;midCover=null;
    }
    private void MidFeed(EventPlayerDeath e) {
        if(dustRound<=0 || e.Userid is not {IsValid:true} down)return;
        if(down.TeamNum==2)crossEvidence.Lost(down.EntityHandle.Raw);
        if(down.TeamNum==3 && e.Attacker is {IsValid:true,TeamNum:2} by)
            crossEvidence.Saw(by.EntityHandle.Raw,e.Weapon);
    }
    // One preferred purchase at most. The shop retains all of its original
    // real-inventory, personal reserve, carry-limit and price checks.
    public static bool WantsMidCover(int round) =>
        activeInstance is {} m && round>0 && m.dustRound==round && !m.betweenRounds &&
        !m.DirectedHold(3) && m.midRead is MidRead.Funded or MidRead.PossibleCarry;
    private static string MidDecision(MidRead read,int b,bool hide,bool screened,bool ownReady) {
        if(b<=0)return "no-cross";
        if(screened)return "screened";
        if(read==MidRead.Pistol)return "pistol";
        if(!ownReady)return "save";
        if(read is MidRead.PossibleCarry or MidRead.Funded)return "scope";
        if(hide || b>=3)return "conceal";
        if(read==MidRead.Unknown && b>=2)return "uncertain";
        return "keep";
    }
    private sealed class MidCover {
        public required Member Owner;
        public required Member[] Runners;
        public required float Started;
        public float Sent;
        public int Entity;
        public float LastMoving=-100,CrossAt=-1,Effect=-1;
        public int CrossSlot=-1;
        public readonly HashSet<int> Passed=new();
    }
    private MidCover? midCover;
    private bool HazedMid() => smokeClouds.Values.Any(v=>v.Until>Server.CurrentTime &&
        Math.Abs(v.At.Z+104)<160 && (v.At.Distance2(new Point(-318,2130,-104))<240*240 ||
            v.At.Distance2(new Point(-418,1607,-31))<225*225));
    private bool InCover(int slot)=>midCover is {Entity:0} c && (slot==c.Owner.Slot ||
        c.Runners.Any(v=>v.Slot==slot));
    // Called once after the CT assignments exist. The sender is a real
    // bot with the item in hand or on its belt. Humans never receive holds.
    public static int PlanMidCover(int round,int[] carriers) {
        if(activeInstance is not {} m || round<=0 || round!=m.dustRound || m.midAsked || m.betweenRounds ||
           Rules() is not {WarmupPeriod:false,FreezePeriod:false,BombPlanted:false} || m.DirectedHold(3))return -1;
        if(!m.plans.TryGetValue(3,out var plan) || !IsDefensePlan(plan.Play) || m.pending.ContainsKey(3))return -2;
        m.midAsked=true;
        return m.StartCover(plan,carriers);
    }
    private int StartCover(Plan plan,int[] carriers) {
        var all=LivePlayers().Where(p=>p.TeamNum==3 && IsAvailableBot(p) && Present(p) &&
            plan.Roles.TryGetValue(p.Slot,out var r) && r.Pawn==p.PlayerPawn.Raw).ToArray();
        int Area(CCSPlayerController p)=>plan.Roles[p.Slot].Area;
        bool Free(CCSPlayerController p)=>!Reserved(p.Slot) && !Fighting(p) && !HoldingGrenade(p) &&
            !p.PlayerPawn.Value!.IsDefusing && !p.HasBeenControlledByPlayerThisRound;
        var mark=new Point(-170,2129,-124);
        // Use a human's actual route only. Their slot never acquires a task.
        var runningHumans=LivePlayers().Where(p=>p.TeamNum==3 && !p.IsBot && !p.ControllingBot && Route(p) &&
            p.PlayerPawn.Value!.AbsVelocity.X < -72 && !Fighting(p)).ToArray();
        int b=all.Count(p=>Area(p)==2 && Free(p) && Route(p))+runningHumans.Length;
        bool unusual=plan.Play is Order.StackA or Order.StackB or Order.RetakeA or Order.RetakeB;
        string decision=MidDecision(midRead,b,unusual,HazedMid(),all.Count(HasPrimary)>=Math.Min(2,all.Length));
        int Skip(string why) {
            Logger.LogInformation("mid choice round={Round} band={Band} B={Count} decision={Why} carriers={Items}",dustRound,midRead,b,why,carriers.Length);
            string text=why switch {
                "pistol"=>"手枪局留道具","no-cross"=>"没有队友过点","save"=>"己方装备吃紧","keep"=>"普通站位，保留道具",
                "screened"=>"中门已有烟","no-owner"=>"没有合适的持雷队友","no-partner"=>"没有合适的过点队友",_=>"队友任务冲突"
            };
            Note(3,"中门决策","不交过点雷",ReadLabel(midRead)+"，"+text);
            return -1;
        }
        if(decision is not ("scope" or "conceal" or "uncertain"))return Skip(decision);
        if(Nav()==null)return Skip("nav");
        // The owner must already be taking the B/mid route. Do not conscript an
        // A defender or make a player stop to wait for someone else's utility.
        bool Route(CCSPlayerController p) {
            var x=Position(p);
            return x.X is > -35 and <490 && x.Y is >1950 and <2540 && Math.Abs(x.Z+124)<52;
        }
        var candidates=all.Where(p=>Free(p) && Route(p) && Area(p)==2).Concat(runningHumans)
            .OrderBy(p=>Walk(Position(p),mark)).ToArray();
        var owner=all.Where(p=>carriers.Contains(p.Slot) && Free(p) && Route(p) &&
                Area(p) is 2 or 3 && candidates.Any(q=>q.Slot!=p.Slot) && (Position(p).Y>2290 || ClearLane(Position(p),mark)))
            .OrderBy(p=>Walk(Position(p),mark)+(Area(p)==3?42:0)).FirstOrDefault();
        if(owner==null){
            if(carriers.Length>0)Logger.LogInformation("mid route skipped crew={Crew}",
                string.Join(",",all.Where(p=>carriers.Contains(p.Slot)).Select(p=>$"{p.Slot}/area{Area(p)}/{(Free(p)?"free":"busy")}/{Position(p).X:F0},{Position(p).Y:F0}")));
            return Skip(candidates.Length==0?"no-partner":"no-owner");
        }
        var movers=candidates.Where(p=>p.Slot!=owner.Slot).ToArray();
        if(movers.Length==0)return Skip("no-partner");
        float now=Server.CurrentTime;
        midCover=new(){Owner=MemberOf(owner),Runners=movers.Select(MemberOf).ToArray(),Started=now};
        // Give both bots a non-stop approach out of their actual spawns.
        // Stop just the owner's run input at the hand-off to the item module.
        void RunLane(CCSPlayerController p,Point end,float seconds) {
            if(!p.IsBot)return;
            var at=Position(p);
            if(!ClearLane(at,end)) {
                // Rear spawns can have a wall between them and the exit.
                // Take only the clear ramp segment, then resume the route.
                end=p.Slot==owner.Slot?new Point(150,2170,-124):new Point(183,2220,-124);
                if(at.Y<2260 || !ClearLane(at,end))return;
            }
            WalkNear(p,end,now+seconds,true);
            if(footwork.TryGetValue(p.Slot,out var step) && step.To==end)step.Crossing=true;
        }
        RunLane(owner,new Point(-55,2148,-124),2.25f);
        var first=movers[0];
        RunLane(first,new Point(-404,2228,-124),4.1f);
        Note(3,"中门决策","行进中过点掩护",ReadLabel(midRead)+"，B 队员照常过点");
        Logger.LogInformation("mid choice round={Round} band={Band} B={Count} decision={Why} sender={Slot} partners={Mates}",dustRound,midRead,b,decision,owner.Slot,string.Join(",",movers.Select(p=>p.Slot)));
        return owner.Slot;
    }
    private bool PendingOtherMove(int slot)=>Busy(slot) || waitingWave.ContainsKey(slot) ||
        shortMoves.ContainsKey(slot) || bypasses.ContainsKey(slot) || flashLinks.ContainsKey(slot);
    private void FinishCover(string why,bool restore) {
        if(midCover is not {} c)return;
        midCover=null;
        // Only the optional running input belongs to this job. The native site
        // routes, including those reissued in the meantime, are still valid.
        foreach(var member in c.Runners.Append(c.Owner))
            if(footwork.TryGetValue(member.Slot,out var f) && f.Crossing && f.Who==member)StopStep(member.Slot);
        if(!betweenRounds && restore && why is ("cancel" or "blocked" or "late"))
            Note(3,"中门决策","取消掩护","队友按原分工行动");
        Logger.LogInformation("mid cover round={Round} result={Why} entity={Entity} elapsed={Elapsed:F2} crossing={Pass:F2} runner={Runner} release={Sent:F2}",
            dustRound,why,c.Entity,(c.Effect>=0?c.Effect:Server.CurrentTime)-c.Started,c.CrossAt,c.CrossSlot,c.Entity>0?c.Sent-c.Started:-1);
    }
    private bool RunningPartner(MidCover c,float now) {
        if(!plans.TryGetValue(3,out var plan) || pending.ContainsKey(3) || DirectedHold(3))return false;
        var sender=ResolveMember(c.Owner);
        bool releasing=c.Entity==0 && sender!=null && Position(sender).X<=-112;
        bool valid=false, inLane=false;
        foreach(var member in c.Runners) {
            if(ResolveMember(member) is not {} p || !Present(p))continue;
            if(p.IsBot && (!plan.Roles.TryGetValue(p.Slot,out var r) || r.Pawn!=member.Pawn || r.Area!=2 ||
                PendingOtherMove(p.Slot) || HoldingGrenade(p)))continue;
            if(!p.IsBot && p.ControllingBot)continue;
            var at=Position(p);
            if(at.X is < -555 or >500 || at.Y is <1900 or >2545 || Math.Abs(at.Z+124)>87)continue;
            if(at.X<=-310 && c.Passed.Add(p.Slot)) {c.CrossAt=now-c.Started;c.CrossSlot=p.Slot;}
            if(c.Entity>0 || Fighting(p) || c.Passed.Contains(p.Slot) || at.X<=-174 ||
               !p.IsBot && p.PlayerPawn.Value!.AbsVelocity.X> -30f)continue;
            // If the only runner is already a full stride ahead of a
            // trailing owner, no stop can make that timing work. Keep moving.
            if(now-c.Started>1.28f && sender!=null && Position(sender).X-at.X>140f)continue;
            inLane=true;
            var velocity=p.PlayerPawn.Value!.AbsVelocity;
            if(releasing) {
                // At the actual hand-off, an earlier speed sample cannot
                // justify a late event. Re-check this partner, not the group.
                if(at.X < -130 || at.X>221 || at.Y>2310 || velocity.X> -82)continue;
                float eta=(at.X+310)/Math.Clamp(-velocity.X,180,250);
                if(eta>=.79f && eta<=2.58f)valid=true;
                continue;
            }
            // Rear CT spawns first run down the ramp, then turn towards B.
            // Count that short approach only for an assigned bot still leaving
            // spawn. A turn towards A, a stop or a completed pass ends the job.
            bool onRamp=p.IsBot && at.Y>2200 && now-c.Started<2.35f &&
                velocity.Y < -55 && velocity.X<60;
            if(velocity.X>=-40f && !onRamp)continue;
            if(now-c.Started<.85f || at.X<360 && at.Y<2420)valid=true;
        }
        if(releasing)return valid;
        if(valid)c.LastMoving=now;
        // Permit normal spawn acceleration and a brief change of direction.
        // An ally already across, stalled, dead or redirected is no justification.
        return inLane && (valid || now-c.Started<.85f || now-c.LastMoving<.5f);
    }
    public static bool MidCoverReady(int slot) => activeInstance is {} m && m.midCover is {} s &&
        slot==s.Owner.Slot && m.ResolveMember(s.Owner)!=null && s.Entity==0 && !m.HazedMid() &&
        !m.betweenRounds && m.RunningPartner(s,Server.CurrentTime);
    public static bool MidCoverPrepare(int slot) {
        if(!MidCoverReady(slot) || activeInstance is not {} m)return false;
        if(m.footwork.TryGetValue(slot,out var step) && step.Crossing)m.StopStep(slot);
        return true;
    }
    public static void MidCoverUpdate(int slot,int entity) {
        if(activeInstance is not {} m || m.midCover is not {} c || c.Owner.Slot!=slot || c.Entity!=0)return;
        if(entity<=0){m.FinishCover("cancel",true);return;}
        c.Entity=entity;c.Sent=Server.CurrentTime;
    }
    private void MidEvent(EventHegrenadeDetonate e) {
        if(midCover is not {} c || c.Entity<=0 || c.Entity!=e.Entityid || e.Userid is not {IsValid:true} p ||
            p.EntityHandle.Raw!=c.Owner.Controller || p.PlayerPawn.Raw!=c.Owner.Pawn)return;
        var at=new Point(e.X,e.Y,e.Z);
        bool close=Walk(at,new Point(-418,1607,-31))<145;
        RunningPartner(c,Server.CurrentTime);
        // Observe the real event. A HE must never become a synthetic smoke.
        c.Effect=Server.CurrentTime;
        if(!close){FinishCover("outside",true);return;}
        // A teammate can cross just after the effect. Keep only the
        // observation window open. No movement or input is issued here.
        foreach(var r in c.Runners)
            if(footwork.TryGetValue(r.Slot,out var step) && step.Crossing && step.Who==r)StopStep(r.Slot);
        ObservePass(c,c.Effect);
    }
    private void ObservePass(MidCover c,float now) {
        if(c.CrossAt>=0 && Math.Abs(c.Effect-c.Started-c.CrossAt)<=1.05f)FinishCover("covered",true);
        else if(now-c.Effect>1.05f)FinishCover("unconfirmed",true);
    }
    private void TickMid() {
        if(midCover is not {} c)return;
        float now=Server.CurrentTime;
        if(betweenRounds || !Current(c.Owner.Ticket)){FinishCover("reset",false);return;}
        RunningPartner(c,now);
        if(c.Effect>=0){ObservePass(c,now);return;}
        if(c.Entity>0) {
            if(now-c.Sent>2.15f)FinishCover("late",true);
            return;
        }
        // The item controller checks the partner on every pre-release tick.
        // Once it has let go, keep observing through the engine's spawn delay.
        if(BotsStopped() || ResolveMember(c.Owner)==null) { FinishCover("blocked",true);return; }
        if(now-c.Started>4.15f)FinishCover("late",true);
    }
}
