using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private sealed record Rendezvous(Member Who,Point Gate,Point Start,float Since,float ReadyAt=-1);
    private readonly Dictionary<int,Rendezvous> joining=new();
    private sealed record GuardMove(Member Who,Point Goal,Point Start,float Since,bool Holding,bool Anchor,float Next);
    private readonly Dictionary<int,GuardMove> crossfireMoves=new();
    private bool checkPlant,retaking;
    private Receipt plantT,plantCt;
    private void WhenPlanted() {
        EndDefuseJob();finishingClear=false;
        StopPlantEnforcement();
        NewCall(2,"planted");NewCall(3,"planted");
        plantT=Stamp(2);plantCt=Stamp(3);checkPlant=true;retaking=false;
        ClearOpening(keepSites:true);StopLurk("plant");
        if(ctInfoPushSlot>=0){navigation?.Release(ctInfoPushSlot);ctInfoPushSlot=-1;}
        if(plans.Remove(2,out var attack) && IsAttackPlan(attack.Play)){
            Notice(attack,"已经下包，队友转入守包。");
        }
        if(!DirectedHold(2))ReleaseSide(2);
        int epoch=iglEpoch;
        Server.NextFrame(()=>{if(epoch==iglEpoch && !betweenRounds && activeInstance==this)CheckPlant();});
    }
    private void CheckPlant() {
        if(!checkPlant || betweenRounds || Rules()?.BombPlanted!=true || LiveBomb() is not {} bomb ||
            bomb.BombSite is not (0 or 1) || Nav() is not {} nav)return;
        checkPlant=false;
        RecordIglPlant(bomb.BombSite);
        RetargetManualSaves();
        if(Current(plantT) && !DirectedHold(2))GuardSite(bomb,nav);
        if(Current(plantCt))ReactToPlant();
    }
    private bool ReactToPlant() {
        if(Rules()?.BombPlanted!=true || LiveBomb() is not {} bomb || bomb.BombSite is not (0 or 1) ||
            Nav() is not {} nav || DirectedHold(3) || pending.ContainsKey(3))return false;
        bool planned=plans.TryGetValue(3,out var defense) && IsDefensePlan(defense.Play);
        if(!planned && playerDirectedSides.Contains(3))return false;
        if(!planned && retaking)return true;
        if(planned){
            plans.Remove(3);
            if(defense!.Caller!=0)Notice(defense,"已确认下包，按队友位置和剩余时间回防。");
        }
        retaking=true;
        ReleaseSide(3);
        BeginRetake(bomb,nav);
        return true;
    }

    private static bool CanWaitForRetake(float seconds,float distance,bool kit,float delay=0) {
        // Conservative arrival estimate. Shorten the wait immediately when the
        // available budget shrinks, including after the kit carrier goes down.
        return seconds>(kit?5:10)+Math.Max(0,distance-70)/178f+4.25f+delay;
    }
    private static bool HasKit(CCSPlayerController p)=>p.PlayerPawn.Value?.ItemServices?.As<CCSPlayer_ItemServices>().HasDefuser==true;
    private static bool UsefulGate(Point start,Point goal,Point gate) {
        float direct=MathF.Sqrt(Distance3(start,goal)),leg=MathF.Sqrt(Distance3(start,gate)),
              end=MathF.Sqrt(Distance3(gate,goal));
        // A shortcut on the map overview may actually be another floor.
        // A meeting point should be reachable within the join timeout.
        return Math.Abs(goal.Z-gate.Z)<=110 && Math.Abs(start.Z-gate.Z)<=165 &&
            end<direct-150 && end is >=270 and <980 && leg+end<direct*1.32f+65 && leg<=1380;
    }
    private static IEnumerable<Point> MeetingPoints(Court map,int area,SiteScheme scheme) {
        foreach(var g in scheme.Gates)yield return g;
        // Also consider a verified approach from the other site. This avoids
        // making everyone run back towards spawn before regrouping.
        foreach(var route in new[]{map.Trails[area+7],map.Trails[area+5]}) {
            float path=0;
            for(int k=route.Length-2;k>=0;k--) {
                path+=Walk(route[k],route[k+1]);
                if(path>940)break;
                if(path>370 && MathF.Abs(route[k].Z-scheme.Center.Z)<110 &&
                    Walk(scheme.Center,route[k])>300 && scheme.Gates.All(g=>Walk(route[k],g)>125)){
                    yield return route[k];break;
                }
            }
        }
    }
    private bool stagedRetake;
    private float checkJoinAt;
    private void BeginRetake(CPlantedC4 bomb,Navigation nav) {
        stagedRetake=false;
        checkJoinAt=Server.CurrentTime+1.5f;
        PlanRetake(bomb,nav,false);
    }
    private void PlanRetake(CPlantedC4 bomb,Navigation nav,bool regroup) {
        int area=bomb.BombSite+1;
        int target=area==2?Sites().B:Sites().A;
        if(target<0)return;
        iglDirectTargetSite[3]=area;
        var map=Layout();
        var scheme=area==2?map?.B:map?.A;
        var objective=scheme?.Center??(area==2?defenseB:defenseA);
        var ct=LivePlayers().Where(p=>p.TeamNum==3 && IsAvailableBot(p) && Present(p) &&
            !Busy(p.Slot) && !p.PlayerPawn.Value!.IsDefusing && !Fighting(p) &&
            (!regroup || !IsOccupied(p) && !Reserved(p.Slot) && Intent(p)==area && nav.IsControlled(p.Slot))).ToArray();
        float now=Server.CurrentTime,left=bomb.C4Blow-now;
        if(regroup && (ct.Length<2 || left<18f))return;
        int direct=0;
        var delayed=new List<(CCSPlayerController Player,Point Gate)>();
        foreach(var p in ct.OrderByDescending(HasKit)) {
            if(scheme==null || objective is not {} obj || HoldingGrenade(p) || ct.Length<2)continue;
            var at=Position(p);
            float d=MathF.Sqrt(Distance3(at,obj));
            if(d<745 || !CanWaitForRetake(left,d,HasKit(p),3f))continue;
            var gates=MeetingPoints(map!,area,scheme).Where(g=>UsefulGate(at,obj,g))
                .OrderBy(g=>Walk(g,at)+.42f*Walk(g,obj)+delayed.Count(v=>Walk(v.Gate,g)<160)*235).ToArray();
            if(gates.Length>0)delayed.Add((p,gates[0]));
        }
        // A player already at the site should not wait for a remote rendezvous.
        // Avoid an isolated wait when the other arrival is several seconds behind.
        var expected=delayed.Select(t=>(Id:t.Player.Slot,D:Walk(Position(t.Player),t.Gate))).ToArray();
        delayed.RemoveAll(a=>!expected.Any(b=>b.Id!=a.Player.Slot && Math.Abs(Walk(Position(a.Player),a.Gate)-b.D)<=560));
        if(delayed.Count<2)delayed.Clear();
        if(regroup && delayed.Count==0)return;
        foreach(var (p,gate) in delayed.Take(3)) {
            Withdraw(p.Slot,"rally");
            nav.Point(p.Slot,gate);
            if(!nav.IsControlled(p.Slot))continue;
            joining[p.Slot]=new(MemberOf(p),gate,Position(p),now);
            assigned[p.Slot]=(3,p.PlayerPawn.Raw,-1);aiControlledSlots.Add(p.Slot);
        }
        stagedRetake=joining.Count>=2;
        if(regroup) {
            if(stagedRetake) {
                Note(3,"队内协同","回防接应","队友靠近，分入口等齐");
                Logger.LogInformation("retake link area={Area} gather={Count} seconds={Left:F1}",area,joining.Count,left);
            }
            return;
        }
        foreach(var p in ct.Where(p=>!joining.ContainsKey(p.Slot))) {
            if(GoRetake(p,area,target,nav))direct++;
        }
        if(direct>0)TriggerExecuteUtilityWindow(3,5f);
        string action=area==2?"回防 B":"回防 A";
        Book(3).Roles=ct.Where(p=>joining.ContainsKey(p.Slot) || Intent(p)==area)
            .Select(p=>ReportName(p)+(joining.ContainsKey(p.Slot)?" · 集合":" · 就近回防")).ToArray();
        if(joining.Count+direct>0)
            Track(3,"队内协同",action,joining.Count>0?"远处队员先会合":"按时间与位置直接回防",joining.Count+direct);
        else if(LivePlayers().Any(p=>p.TeamNum==3))
            Track(3,"队内协同",action,"交火或已有任务，暂不改动走位",0);
        Logger.LogInformation("retake start area={Area} gather={Count} direct={Direct} seconds={Left:F1}",area,joining.Count,direct,left);
    }
    private bool GoRetake(CCSPlayerController p,int area,int idx,Navigation nav) {
        if(idx<0 || Busy(p.Slot) || !IsAvailableBot(p) || !Present(p) || p.PlayerPawn.Value!.IsDefusing || Fighting(p))return false;
        Withdraw(p.Slot,"retake");
        if(!nav.MoveToSite(p.Slot,idx))return false;
        assigned[p.Slot]=(3,p.PlayerPawn.Raw,area);aiControlledSlots.Add(p.Slot);return true;
    }
    // The engine still owns the interaction, its timer and the outcome. Once all
    // attackers have died, one live CT receives a task for the planted entity.
    private sealed class DefuseJob {
        public required Member Who;
        public required uint Bomb;
        public float Best,ProgressAt,Issued,NearSince,RetryAt,NextStep;
        public int Attempts;
        public bool Moving;
        public long Use;
    }
    private DefuseJob? defuseJob;
    private bool finishingClear;
    private void EndDefuseJob() {
        if(defuseJob is not {} job)return;
        defuseJob=null;
        if(footwork.TryGetValue(job.Who.Slot,out var walk) && walk.Finishing && walk.Who==job.Who)StopStep(job.Who.Slot);
        if(job.Use>0)intelController?.CancelUsercmdInjection(job.Who.Slot,job.Use);
        if(job.Moving && ResolveMember(job.Who)!=null)navigation?.Release(job.Who.Slot);
    }
    private static bool CloseForUse(Point feet,Point pos) =>
        Math.Abs(feet.Z-pos.Z)<49 && Distance3(feet,pos)<=58*58;
    private static float FinishCost(Point feet,Point pos,bool kit) =>
        Math.Max(0,Walk(feet,pos)-45f)/210f+(kit?5:10);
    // Recover a stalled final approach via floor-checked, short waypoints only.
    // Never pull an active defuser off the item or aim a player's view for them.
    private void CloseLastGap(CCSPlayerController bot,DefuseJob job,Point at,Point item,float now,Navigation nav) {
        if(now<job.NextStep || now-job.ProgressAt<.74f || !Present(bot) || HoldingGrenade(bot) ||
           bot.PlayerPawn.Value is not {IsDefusing:false} body || (body.Flags&1)==0 ||
           Math.Abs(at.Z-item.Z)>58 || !SharedLevel(at,item))return;
        float dist=Flat(at,item);
        if(dist<29 || dist>340)return;
        job.NextStep=now+.64f;
        float dx=(item.X-at.X)/dist,dy=(item.Y-at.Y)/dist;
        bool Pad(Point goal) {
            if(!SameFloorStep(at,goal))return false;
            // Do not steer through a teammate occupying an approach.
            if(LivePlayers().Any(x=>x.TeamNum==3 && x.Slot!=bot.Slot && Distance3(Position(x),goal)<38*38))return false;
            if(job.Moving){nav.Release(bot.Slot);job.Moving=false;}
            WalkNear(bot,goal,now+.55f,true);
            if(!footwork.TryGetValue(bot.Slot,out var step) || step.Who!=job.Who || step.To!=goal)return false;
            step.Finishing=true;
            Logger.LogInformation("finish step slot={Slot} gap={Dist:F0} attempt={Attempt}",bot.Slot,dist,job.Attempts);
            return true;
        }
        var ahead=Math.Min(118f,dist-16f);
        if(job.Attempts++%3!=2 && Pad(new(at.X+dx*ahead,at.Y+dy*ahead,at.Z)))return;
        float sign=job.Attempts%2==0?1:-1;
        foreach(float side in new[]{sign*74,-sign*74})
            foreach(float f in new[]{34f,-22f})
                if(Pad(new(at.X+dx*f-dy*side,at.Y+dy*f+dx*side,at.Z)))return;
    }

    private bool FinishClearSite(float now,Navigation nav) {
        if(betweenRounds || Rules() is not {BombPlanted:true,FreezePeriod:false,WarmupPeriod:false} ||
           LiveBomb() is not {AbsOrigin:{} location,CannotBeDefused:false} bomb ||
           bomb.C4Blow<=now || DirectedHold(3) || pending.ContainsKey(3)) {
            EndDefuseJob();finishingClear=false;return false;
        }
        var bodies=SavePlayers();
        // Count real living bodies, including human-controlled bots. Never use
        // opponent coordinates, or treat a brief absence of observations as a wipe.
        if(bodies.Any(x=>x.Player.TeamNum==2)) {
            EndDefuseJob();finishingClear=false;return false;
        }
        var item=Point.At(location);
        float left=bomb.C4Blow-now;
        if(!finishingClear) {
            finishingClear=true;
            foreach(var order in joining.Values.ToArray()) {
                if(ResolveMember(order.Who) is {} member)Withdraw(member.Slot,"site clear");
            }
            joining.Clear();
            Logger.LogInformation("finish cleared area={Site} ct={Count} left={Time:F2}",bomb.BombSite+1,bodies.Length,left);
        }
        if(defuseJob is {} old && (old.Bomb!=bomb.EntityHandle.Raw || ResolveMember(old.Who)==null))EndDefuseJob();
        var active=bodies.FirstOrDefault(x=>x.Player.TeamNum==3 &&
            (x.Body.IsDefusing || bomb.BeingDefused && x.Body.EntityHandle.Raw==bomb.BombDefuser.Raw));
        if(active!=null || bomb.BeingDefused) {
            // Never displace an in-progress action, even for a faster teammate.
            if(active!=null && defuseJob is {} other && active.Body.EntityHandle.Raw!=other.Who.Pawn)EndDefuseJob();
            if(active!=null && IsAvailableBot(active.Player) && Present(active.Player)) {
                if(defuseJob is {Moving:true} engaged) {
                    nav.Release(engaged.Who.Slot);engaged.Moving=false;
                }
                int activeSlot=active.Player.Slot;
                if(defuseJob?.Who.Pawn==active.Body.EntityHandle.Raw) {
                    // The short approach can still be alive on this frame. Stop
                    // movement only. Withdraw would also release the held use.
                    if(footwork.TryGetValue(activeSlot,out var step) && step.Finishing)StopStep(activeSlot);
                } else if(assigned.ContainsKey(activeSlot) || footwork.ContainsKey(activeSlot))
                    Withdraw(activeSlot,"native defuse");
            }
            return true;
        }
        // A manual save takes precedence. An old automatic save can be cancelled
        // if the fight ended and the remaining time now permits an attempt.
        var choices=bodies.Select(v=>v.Player).Where(p=>p.TeamNum==3 && IsAvailableBot(p) && Present(p) &&
            !p.ControllingBot && autoSaves.GetValueOrDefault(p.Slot)?.Manual!=true &&
            DefuseTime(Walk(Position(p),item),HasKit(p))<=left+.05f)
            .OrderBy(p=>FinishCost(Position(p),item,HasKit(p))).ThenBy(p=>p.Slot).ToArray();
        if(choices.Length==0){EndDefuseJob();return true;}
        var chosen=defuseJob is {} prev?choices.FirstOrDefault(p=>p.PlayerPawn.Raw==prev.Who.Pawn):null;
        if(chosen!=null && defuseJob is {} current) {
            float gap=Walk(Position(chosen),item);
            if(gap<current.Best-30) {current.Best=gap;current.ProgressAt=now;}
            var next=choices.FirstOrDefault(p=>p.Slot!=chosen.Slot);
            // A blocked interaction just under 60 units away is still a stall.
            bool jammed=now-current.ProgressAt>2.6f && (gap>60 || current.RetryAt>0 || current.Attempts>0);
            if(next!=null && (jammed || FinishCost(Position(chosen),item,HasKit(chosen))>left &&
                 FinishCost(Position(next),item,HasKit(next))+.5f<left)) {
                EndDefuseJob();chosen=next;
            }
        }
        if(chosen==null){ EndDefuseJob();chosen=choices[0]; }
        int slot=chosen.Slot;
        if(defuseJob==null) {
            if(Saving(slot))EndSave(slot,"clear site");
            Withdraw(slot,"finish objective");
            defuseJob=new DefuseJob{Who=MemberOf(chosen),Bomb=bomb.EntityHandle.Raw,
                Best=Walk(Position(chosen),item),ProgressAt=now};
            string why=HasKit(chosen)?"有钳，直接拆包":"清场，直接拆包";
            Track(3,"队内协同",ReportName(chosen)+" 拆包",why,1);
            Logger.LogInformation("finish assign slot={Slot} kit={Kit} gap={Gap:F0} left={Left:F2}",slot,HasKit(chosen),defuseJob.Best,left);
        }
        var job=defuseJob;
        var at=Position(chosen);
        if(!CloseForUse(at,item)) {
            job.NearSince=0;
            if(job.Use>0){intelController?.CancelUsercmdInjection(slot,job.Use);job.Use=0;}
            CloseLastGap(chosen,job,at,item,now,nav);
            if(footwork.TryGetValue(slot,out var approaching) && approaching.Finishing)return true;
            if(!job.Moving || !nav.IsControlled(slot) || now-job.Issued>2.8f) {
                nav.Point(slot,item);job.Moving=true;job.Issued=now;
            }
            return true;
        }
        if(job.Moving || nav.IsControlled(slot)){nav.Release(slot);job.Moving=false;}
        if(job.NearSince==0)job.NearSince=now;
        if(footwork.TryGetValue(slot,out var close) && close.Finishing)StopStep(slot);
        if(now-job.NearSince>=.7f)CloseLastGap(chosen,job,at,item,now,nav);
        // Let CS2 initiate first where possible. Issue a single uninterrupted
        // Use if it hasn't started. A failed attempt can be retried in range.
        if(now<job.RetryAt || now-job.NearSince<.2f && left>(HasKit(chosen)?5.6f:10.6f))return true;
        try {intelController??=intelControllerCap.Get();} catch(KeyNotFoundException){return true;}
        if(intelController==null)return true;
        if(job.Use>0)intelController.CancelUsercmdInjection(slot,job.Use);
        job.Use=intelController.InjectUsercmd(slot,(ulong)PlayerButtons.Use,HasKit(chosen)?5600:10600);
        job.RetryAt=now+.85f;
        Logger.LogInformation("finish interact slot={Slot} gap={Gap:F0} left={Left:F2} sent={Sent}",
            slot,Walk(at,item),left,job.Use>0);
        return true;
    }

    private void TickRetake(float now,Navigation nav) {
        if(FinishClearSite(now,nav))return;
        // They can be on the far side when the objective goes down. Recheck
        // on approach, once per second, and never re-form after a release.
        if(joining.Count==0 && retaking && !stagedRetake && now>=checkJoinAt && Current(plantCt) &&
            !playerDirectedSides.Contains(3) && !DirectedHold(3) && !pending.ContainsKey(3) &&
            LiveBomb() is {BeingDefused:false} active) {
            checkJoinAt=now+1f;
            PlanRetake(active,nav,true);
        }
        if(joining.Count==0)return;
        var c4=LiveBomb();
        bool valid=c4!=null && !DirectedHold(3);
        float left=valid?c4!.C4Blow-now:0;
        int ready=0;
        string? because=null;
        foreach(var task in joining.Values.ToArray()) {
            var p=ResolveMember(task.Who);
            if(!valid || p==null || Busy(task.Who.Slot) || p.PlayerPawn.Value!.IsDefusing || Fighting(p)) {
                int slot=task.Who.Slot;joining.Remove(slot);
                if(Current(task.Who.Ticket) && assigned.Remove(slot)){
                    nav.Release(slot);aiControlledSlots.Remove(slot);
                }
                if(p!=null && Fighting(p))because="队员已接触";
                continue;
            }
            var at=Position(p);int id=p.Slot;
            var center=c4!.BombSite==1?defenseB:defenseA;
            float d=center.HasValue?MathF.Sqrt(Distance3(at,center.Value)):1200;
            if(!CanWaitForRetake(left,d,HasKit(p),1.8f))because="时间收紧";
            if(now-task.Since>8.5f || now-task.Since>2.5f && Distance3(at,task.Start)<68*68)because="取消无效等待";
            if(task.ReadyAt>=0 && Distance3(at,task.Gate)>210*210){because="队友已越过集合点";continue;}
            if(Distance3(at,task.Gate)<140*140 || task.ReadyAt>=0) {
                ready++;
                if(task.ReadyAt<0){
                    joining[id]=task with{ReadyAt=now};
                    if(!HoldingGrenade(p))nav.Hold(id);
                } else if(now-task.ReadyAt>1.65f)because="前点到位";
            }
        }
        if(!valid||joining.Count==0)return;
        if(ready>=2)because="两人到位";
        if(joining.Count==1)because="同伴无法到位";
        if(because==null)return;
        int area=c4!.BombSite+1;
        var (a,b)=Sites();
        int moved=0;
        foreach(var r in joining.Values.ToArray()){
            joining.Remove(r.Who.Slot);
            if(ResolveMember(r.Who) is {} p && GoRetake(p,area,area==2?b:a,nav))moved++;
        }
        if(moved>0) {
            TriggerExecuteUtilityWindow(3,5f);
            Track(3,"队内协同",area==2?"合力回防 B":"合力回防 A",because,moved);
        }
        Logger.LogInformation("retake follow ready={Ready} moved={Moved} reason={Why} seconds={Left:F1}",ready,moved,because,left);
    }
    private bool SeesObjective(Point origin,Point objective) {
        var eye=origin with{Z=origin.Z+59};
        var end=objective with{Z=objective.Z+12};
        if(Obscured(eye,end))return false;
        try {
            var hit=Trace.TraceEndShape(new Vector(eye.X,eye.Y,eye.Z),new Vector(end.X,end.Y,end.Z),
                options:new TraceOptions{InteractsWith=Masks.SolidBrushOnly});
            return hit.Fraction>=.985f;
        } catch {return false;}
    }
    // A guard owns an area, not the most recent enemy contact. Retain ownership
    // while the native bot fights and while a smoke temporarily hides the item.
    private float challengeUntil=-1;
    private int challengeSlot=-1;
    private static bool GuardExpired(float remaining,bool roundEnded,bool cancelled) =>
        remaining<=0 || roundEnded || cancelled;
    private static int GuardQuota(int eligible,int attackers,int defenders) =>
        attackers==0 || defenders==0 ? 0 : Math.Min(eligible,2);
    private static bool NearFloor(Point p,Point obj,float radius) =>
        Math.Abs(p.Z-obj.Z)<129 && Distance3(p,obj)<=radius*radius;
    private static bool NeedsReturn(Point at,Point target,Point obj,bool anchor,bool fighting) {
        float leash=anchor?(fighting?148:92):(fighting?208:132);
        return !NearFloor(at,obj,anchor?625:765) || Distance3(at,target)>leash*leash;
    }
    private bool GuardEligible(CCSPlayerController p)=>p.TeamNum==2 && IsAvailableBot(p) && Present(p) &&
        !Busy(p.Slot) && !p.PlayerPawn.Value!.IsDefusing;
    private void StopGuard(int slot,Navigation nav) {
        if(!crossfireMoves.Remove(slot,out var g))return;
        if(footwork.TryGetValue(slot,out var v) && v.Guarding && v.Who==g.Who)StopStep(slot);
        if(!Current(g.Who.Ticket))return;
        if(aiControlledSlots.Remove(slot))nav.Release(slot);
        if(challengeSlot==slot)challengeSlot=-1;
    }
    // Dust II walking positions sampled after real game plants. Validate
    // geometry from the current position and the actual plant before use.
    private static readonly Point[] dustNearPosts={
        new(1128,2402,96),new(955,2484,97),new(1017,2590,97),new(1196,2574,97),new(1105,2643,96),
        new(-1684,2532,8),new(-1366,2566,5),new(-1485,2566,3),new(-1395,2457,4),
        new(-1495,2431,-1),new(-1504,2667,7),new(-1446,2755,14)
    };
    private Point GuardPosition(Point at,Point obj,SiteScheme? site,bool primary,List<Point> taken) {
        bool Useful(Point a) => NearFloor(a,obj,primary?500:660) && Distance3(a,obj)>78*78 &&
            taken.All(t=>Distance3(t,a)>148*148);
        // A Long is connected to the upper A platform via the ramp. A
        // straight order to a point above the player can instead lead under A.
        if(!primary && Server.MapName=="de_dust2" && obj.X>650 && obj.Z>65 &&
           at.X>1160 && at.Y is >1480 and <2570 && at.Z<74) {
            var ramp=new Point(1362,2461,46);
            if(Useful(ramp) && ClearLane(at,ramp))return ramp;
        }
        if(Useful(at) && SeesObjective(at,obj))return at;
        if(primary && Server.MapName=="de_dust2" && NearFloor(at,obj,320)) {
            foreach(var p in dustNearPosts.Where(p=>Useful(p) && NearFloor(p,obj,220) && Math.Abs(at.Z-p.Z)<45)
                        .OrderBy(p=>Walk(at,p)))
                if(ClearLane(at,p) && SeesObjective(p,obj))return p;
        }
        Point? best=null;float cost=float.PositiveInfinity;
        if(site!=null)foreach(var p in site.Spots){
            if(!Useful(p) || !SeesObjective(p,obj))continue;
            // A nearby defender may only change position locally. A route to
            // the far side of a wall can run all the way around the site.
            if(NearFloor(at,obj,765) && (!ClearLane(at,p) || Walk(at,p)>540))continue;
            if(primary && NearFloor(at,obj,180) && Walk(obj,p)>312)continue;
            float score=Walk(at,p)+.37f*Walk(obj,p)-(taken.Count>0?Math.Min(450,Walk(taken[0],p))*.28f:0);
            if(score<cost){best=p;cost=score;}
        }
        if(best is {} chosen)return chosen;
        // A support post may protect a nearby entrance instead of crossing
        // a wall or floor just to obtain an unobstructed view of the item.
        if(!primary && site!=null && NearFloor(at,obj,790)) {
            foreach(var p in site.Spots.Where(p=>Useful(p) && Walk(p,obj)<470 &&
                        Walk(at,p)<425 && ClearLane(at,p)).OrderBy(p=>Walk(at,p)+.50f*Walk(p,obj)))return p;
        }
        if(NearFloor(at,obj,340))return at;
        // A teammate outside the site comes to the known objective. This
        // fallback does not infer the position of an unseen opponent.
        return obj;
    }
    private void GuardSite(CPlantedC4 c4,Navigation nav) {
        challengeSlot=-1;challengeUntil=-1;
        iglDirectTargetSite[2]=c4.BombSite+1;
        AssignGuards(c4,nav,true);
    }
    private void AssignGuards(CPlantedC4 c4,Navigation nav,bool first) {
        if(!Current(plantT) || pending.ContainsKey(2) || DirectedHold(2) || c4.AbsOrigin==null)return;
        var obj=Point.At(c4.AbsOrigin);
        var site=c4.BombSite==1?Layout()?.B:Layout()?.A;
        var all=LivePlayers().ToArray();
        int defenders=all.Count(p=>p.TeamNum==3);
        var bots=all.Where(GuardEligible).ToArray();
        int need=GuardQuota(bots.Length,all.Count(p=>p.TeamNum==2),defenders);
        if(need==0 || !first && crossfireMoves.Count>=need)return;
        bool anchor=crossfireMoves.Values.Any(g=>g.Anchor);
        var taken=crossfireMoves.Values.Select(g=>g.Goal).ToList();
        var previous=crossfireMoves.Count;
        float now=Server.CurrentTime;
        foreach(var p in bots.Where(p=>!crossfireMoves.ContainsKey(p.Slot))
            .OrderBy(p=>NearFloor(Position(p),obj,520) && SeesObjective(Position(p),obj)?0:1)
            .ThenBy(p=>Distance3(Position(p),obj))) {
            if(crossfireMoves.Count>=need)break;
            int slot=p.Slot;
            var at=Position(p);var point=GuardPosition(at,obj,site,!anchor,taken);
            bool holding=Walk(at,point)<77;
            Withdraw(slot,"guard");
            if(holding)nav.Hold(slot);else nav.Point(slot,point);
            if(!nav.IsControlled(slot))continue;
            crossfireMoves[slot]=new(MemberOf(p),point,at,now,holding,!anchor,now+.48f);
            taken.Add(point);aiControlledSlots.Add(slot);
            Logger.LogInformation("guard assign site={Site} slot={Slot} anchor={Anchor} holding={Holding} distance={D:F0} goal={Goal}",c4.BombSite+1,slot,!anchor,holding,Walk(at,obj),point);
            anchor=true;
        }
        if(!first && previous==crossfireMoves.Count)return;
        var jobs=crossfireMoves.Values.Select(t=>ResolveMember(t.Who) is {} bot ?
            ReportName(bot)+(t.Anchor?" · 看包":" · 近点接应"):"").Where(s=>s.Length>0).ToArray();
        Book(2).Roles=jobs;
        if(first) {
            Track(2,"队内协同",c4.BombSite==1?"守 B 包":"守 A 包",
                jobs.Length>=2?"一人看包，另一人留在近点接应":jobs.Length==1?"保留看包人，等拆包声":"没有合适的看包队员",jobs.Length);
            Logger.LogInformation("guard area={Area} nearby={Near} viable={Count} assigned={Moves}",c4.BombSite+1,
                bots.Count(p=>NearFloor(Position(p),obj,760)),bots.Length,jobs.Length);
        } else Note(2,"队内协同","补上看包位","队友已接替看包");
    }
    private void CloseGuardStep(CCSPlayerController p,GuardMove g,Point dest,float now,bool urgent) {
        if(HoldingGrenade(p) || footwork.ContainsKey(p.Slot))return;
        var at=Position(p);
        if(Walk(at,dest) is <40 or >380 || Math.Abs(at.Z-dest.Z)>64 || !ClearLane(at,dest))return;
        WalkNear(p,dest,now+(urgent?.54f:.38f),true);
        if(footwork.TryGetValue(p.Slot,out var step) && step.Who==g.Who && step.To==dest)step.Guarding=true;
    }
    private void UpdateCrossfireMoves() {
        if(Nav() is not {} nav)return;
        if(checkPlant)CheckPlant();
        float now=Server.CurrentTime;
        TickRetake(now,nav);
        if(Rules()?.BombPlanted!=true || !Current(plantT) || DirectedHold(2) ||
            pending.ContainsKey(2) || LiveBomb() is not {} bomb || bomb.AbsOrigin==null ||
            GuardExpired(bomb.C4Blow-now,betweenRounds,BotsStopped())) {
            foreach(int k in crossfireMoves.Keys.ToArray())StopGuard(k,nav);
            return;
        }
        var item=Point.At(bomb.AbsOrigin);
        foreach(var (slot,g) in crossfireMoves.ToArray())
            if(ResolveMember(g.Who) is not {} p || !GuardEligible(p))StopGuard(slot,nav);
        if(crossfireMoves.Count>0 && !crossfireMoves.Values.Any(g=>g.Anchor)){
            var g=crossfireMoves.Values.First();
            crossfireMoves[g.Who.Slot]=g with{Anchor=true};
            Logger.LogInformation("guard handover slot={Slot}",g.Who.Slot);
        }
        if(crossfireMoves.Count<2)AssignGuards(bomb,nav,false);
        if(crossfireMoves.Count==0)return;
        if(HeardDefuse() && (challengeSlot<0 || !crossfireMoves.ContainsKey(challengeSlot) || now>challengeUntil)) {
            // Only the closest suitable checker moves on an audible tap, even
            // in smoke. The other bot covers. No use of a hidden defuser handle.
            challengeSlot=crossfireMoves.Values.OrderBy(g=>Distance3(Position(ResolveMember(g.Who)!),item))
                .First().Who.Slot;challengeUntil=now+5.25f;
            Logger.LogInformation("guard check slot={Slot} others={Others}",challengeSlot,crossfireMoves.Count-1);
        }
        foreach(var (slot,g) in crossfireMoves.ToArray()){
            var p=ResolveMember(g.Who);
            if(p==null)continue;
            var at=Position(p);
            bool fight=Fighting(p);
            bool check=slot==challengeSlot && now<=challengeUntil;
            bool sight=SeesObjective(at,item);
            bool blocked=check && (!sight || !NearFloor(at,item,230));
            bool returnHome=NeedsReturn(at,g.Goal,item,g.Anchor,fight);
            if(!fight && g.Anchor && !sight && !blocked && now-g.Since>1.45f && now>g.Next &&
               !Obscured(at with{Z=at.Z+58},item with{Z=item.Z+14}) && NearFloor(at,item,640)){
                var place=GuardPosition(at,item,bomb.BombSite==1?Layout()?.B:Layout()?.A,true,new());
                if(Walk(place,at)>90 && ClearLane(at,place) && SeesObjective(place,item)){
                    nav.Point(slot,place);
                    crossfireMoves[slot]=g with{Goal=place,Since=now,Next=now+1.2f,Holding=false};
                    continue;
                }
            }
            if(blocked || returnHome || !g.Holding && Walk(at,g.Goal)>84) {
                var dest=blocked?item:g.Goal;
                if(footwork.TryGetValue(slot,out var step) && step.Guarding && step.To!=dest)StopStep(slot);
                if(!fight || returnHome && !blocked)CloseGuardStep(p,g,dest,now,true);
                if(now>=g.Next || !nav.IsControlled(slot)) {
                    if(!blocked && !NearFloor(at,item,760) && now-g.Since>4.5f && Walk(at,item)+90<Walk(at,dest))dest=item;
                    nav.Point(slot,dest);
                    crossfireMoves[slot]=g with{Next=now+.84f,Holding=false};
                    if(g.Holding || !nav.IsControlled(slot))
                        Logger.LogInformation("guard recover slot={Slot} tap={Tap} distance={D:F0}",slot,blocked,Walk(at,item));
                }
                continue;
            }
            if(!g.Holding || !nav.IsControlled(slot)) {
                nav.Hold(slot);crossfireMoves[slot]=g with{Holding=true,Next=now+.33f};
            }
            // The game retains aim, shooting, peeking and nearby fights.
            // Only counter movement away from a live post, and only while idle.
            if(!fight && !check)CloseGuardStep(p,g,g.Goal,now,false);
        }
    }
}
