using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // Observe progress towards a known assignment, not facing or crosshair motion.
    // A detour only borrows an existing move. It cannot create a combat task.
    private sealed record WalkGoal(int Area, int Lane, Point Target, bool Rally);
    private sealed class Progress {
        public required Member Who;
        public required WalkGoal Goal;
        public Point Last, Back, Jam;
        public float Since, Retry, Closest, ImprovedAt;
        public int Tries;
    }
    private sealed record Bypass(Progress Job,Point[] Path,int Index,float Started,float StepAt);
    private readonly Dictionary<int,Progress> walkProgress=new();
    private readonly Dictionary<int,Bypass> bypasses=new();
    private void ForgetProgress(int slot,bool release=true) {
        walkProgress.Remove(slot);
        if(InQueue(slot))StopStep(slot);
        if(bypasses.Remove(slot)){
            StopStep(slot);
            if(release)navigation?.Release(slot);
        }
    }
    private void ClearProgress(byte side) {
        foreach(var (slot,state) in walkProgress.ToArray())
            if(state.Who.Side==side)ForgetProgress(slot);
    }
    private WalkGoal? TravelGoal(CCSPlayerController p,Court map) {
        if(Climbing(p.Slot) || Keeping(p.Slot) || OnWatch(p.Slot))return null;
        int slot=p.Slot;
        if(!Present(p) || p.HasBeenControlledByPlayerThisRound || !IsAvailableBot(p) ||
            !assigned.TryGetValue(slot,out var intent) || intent.Pawn!=p.PlayerPawn.Raw || intent.Team!=p.TeamNum ||
            Busy(slot) || InCover(slot) || waitingWave.ContainsKey(slot) || shortMoves.ContainsKey(slot) || flashLinks.ContainsKey(slot) ||
            safeRotates.ContainsKey(slot) || crossfireMoves.ContainsKey(slot)||joining.ContainsKey(slot) ||
            DirectedHold(p.TeamNum) || pending.ContainsKey(p.TeamNum) || ctInfoPushSlot==slot ||
            openingMoves.ContainsKey(slot) || lurk?.Slot==slot || p.PlayerPawn.Value!.IsDefusing ||
            p.TeamNum==2 && (Rules()?.BombPlanted==true || CarriesC4(p) && p.PlayerPawn.Value!.InBombZone))return null;
        Role? role=null;
        if(plans.TryGetValue(p.TeamNum,out var plan) && plan.Roles.TryGetValue(slot,out var r) && r.Pawn==p.PlayerPawn.Raw)
            role=r;
        if(intent.Site is 1 or 2)return new(intent.Site,0,intent.Site==2?map.B.Center:map.A.Center,false);
        if(role is not {Waiting:false,ArrivalHandled:false,Rally:{} point} || plan!.Phase!=0)return null;
        return new(role.Area,role.Lane,point,true);
    }
    private static float Walk(Point a,Point b)=>MathF.Sqrt(Distance3(a,b));
    private static bool Motionless(Point here,Point was,float elapsed,bool crowd) =>
        elapsed>=(crowd?2.25f:3.6f) && Distance3(here,was)<85*85;
    private static IEnumerable<int> TrailOptions(byte side,WalkGoal goal) {
        if(side==2) {
            if(goal.Lane is >=1 and <=4)yield return goal.Lane-1;
            if(goal.Area is 1 or 2) {
                yield return goal.Area+3;
                yield return goal.Area==1?0:2;yield return goal.Area==1?1:3;
            }
        } else if(goal.Area is 1 or 2) {
            yield return goal.Area+5;yield return goal.Area+7;
        } else {yield return 6;yield return 7;}
    }
    private static bool NukeFork(Court map,byte side,Point at) =>
        side==2 && ReferenceEquals(map,LayoutNuke) && Math.Abs(at.Z+412)<68 &&
        at.X is >-795 and <-490 && at.Y is >-1420 and <-988;
    // A third runner can already be beyond the queue by the time it is
    // their turn. Continue from that bend instead of looking for an outer
    // trail behind them. Only the approach to upper A uses this corridor.
    private static bool LobbyBend(Court map,byte side,WalkGoal goal,Point at)=>
        side==2 && ReferenceEquals(map,LayoutNuke) && goal.Area==1 && goal.Lane is 0 or 1 or 2 &&
        Math.Abs(at.Z+412)<60 && at.X is > -728 and < -480 && at.Y is >= -988 and < -615;
    private static bool RampCorner(Court map,byte side,WalkGoal goal,Point at) =>
        ReferenceEquals(map,LayoutNuke) && side==3 && goal.Area is 1 or 2 && Math.Abs(at.Z+412)<80 &&
        at.X is >1060 and <1245 && at.Y is >-508 and <-310;
    private static Point[] Detour(Court map,byte side,WalkGoal goal,Point at,Point back,int attempt) {
        var path=new List<Point>(5);
        // The direct path can aim at the high lip of the T lobby. Re-enter
        // via the floor-level turn even if the assigned goal is already the site.
        if(NukeFork(map,side,at) || LobbyBend(map,side,goal,at)) {
            if(goal.Lane==3 || goal.Lane==0 && goal.Area==2 && (at.Y<-1250 || attempt>0)) {
                if(at.Y>-1240 || at.X>-590)path.Add(new(-710,-1237,-412));
                path.Add(new(-672,-1305,-412));
                path.Add(new(-555,-1544,-412));
                path.Add(new(-374,-1792,-412));
            }else {
                if(at.X>-602 && at.Y< -988) {
                    // Back off perpendicular to the lip first. Cutting the
                    // corner immediately can push two overlapping exits together.
                    path.Add(new(-702,Math.Clamp(at.Y,-1240,-1025),-412));
                }
                if(at.Y<-1110)path.Add(new(-681,-1055,-412));
                // Stay in the outside aisle until past the protruding frame.
                // Turn back in only after crossing the full width of the corner.
                if(at.Y< -988)path.Add(new(-619,-911,-412));
                if(at.Y< -745 || at.X< -631)path.Add(new(-580,-697,-412));
                path.Add(new(-377,-709,-412));
                path.Add(new(-350,-898,-412));
                path.Add(goal.Rally?new(-344,-991,-412):new(-220,-961,-412));
            }
            return path.ToArray();
        }
        if(RampCorner(map,side,goal,at)) {
            // Two defenders can catch on opposite faces of the Hell ladder.
            // Step away from its face before requesting the sloped corridor.
            if(goal.Area==1) {
                // First pull away from the ladder, then round the service
                // door. The two halves of the ladder are separated by a lip.
                if(at.X>=1190 && at.Y<-422){
                    path.Add(new(1266,-528,-412));
                }else if(at.Y<-433) {
                    // The wall ends to the right of the ladder. A diagonal to
                    // the room beyond can leave the hull against the lower lip.
                    path.Add(new(1236,-469,-412));
                    path.Add(new(1266,-535,-412));
                } else {
                    if(at.X<1126 && at.Y>-407)path.Add(new(1106,-296,-412));
                    else if(at.X<1180 && at.Y<-357)path.Add(new(1140,-334,-412));
                    if(at.X<1210)path.Add(new(1225,-319,-412));
                    path.Add(new(1303,-375,-412));
                    path.Add(new(1291,-468,-412));
                    // Keep the northern stream on the outside door. Crossing
                    // back to the window puts both teammates in one opening.
                    path.Add(new(1385,-508,-412));
                    path.Add(new(1458,-510,-412));
                    path.Add(new(1485,-593,-412));
                    path.Add(new(1457,-664,-412));
                    path.Add(new(1462,-781,-412));
                    path.Add(new(1470,-829,-410));
                    path.Add(new(1421,-899,-409));
                    return path.ToArray();
                }
                path.Add(new(1279,-593,-412));
                path.Add(new(1224,-642,-412));
                path.Add(new(1119,-673,-412));
                path.Add(new(1144,-796,-378));
                path.Add(new(1148,-899,-406));
                return path.ToArray();
            }
            // The south player is between a ladder and a solid lip. First
            // walk east, away from both, then turn north around the ladder.
            // On a retry two touching pawns may both be south of the ladder.
            // The one still on the rung uses the other exit instead of
            // pressing into the back of the player at the lip.
            if(at.Y<-433 && (attempt==0 || at.Y<-455 || at.X>1155)) {
                if(at.X<1210)path.Add(new(1236,-469,-412));
                path.Add(new(1286,-402,-412));
                path.Add(new(1218,-307,-412));
            }else {
                if(at.X<1126 && at.Y>-407)path.Add(new(1106,-296,-412));
                else path.Add(new(1115,-364,-412));
            }
            path.Add(new(1117,-245,-412));
            path.Add(new(1151,-99,-412));
            path.Add(new(1065,30,-412));
            return path.ToArray();
        }
        float best=float.MaxValue;
        Point[]? chosen=null;int step=0;
        foreach(int i in TrailOptions(side,goal).Distinct()) {
            var t=map.Trails[i];
            for(int j=0;j<t.Length-1;j++){
                float d=Walk(at,t[j]);
                if(d>470 || Math.Abs(at.Z-t[j].Z)>100)continue;
                // A route already past a rear rally must not lead back to it.
                if(goal.Rally && Walk(goal.Target,t[j])>Walk(goal.Target,at)+230)continue;
                float score=d+Math.Abs(at.Z-t[j].Z)*1.5f+(goal.Lane>0 && i!=goal.Lane-1?115:0);
                if(score>=best)continue;
                best=score;chosen=t;step=j;
            }
        }
        if(attempt>0 && Walk(at,back) is >88 and <340 && Math.Abs(at.Z-back.Z)<66 && ClearLane(at,back))
            path.Add(back);
        if(chosen!=null){
            float length=0;
            for(int n=step;n<chosen.Length && path.Count<4;n++) {
                var next=chosen[n];
                float leg=Walk(next,path.Count==0?at:path[^1]);
                if(leg<93 || Walk(at,next)<83)continue;
                if(leg>490 || length+leg>760 || Walk(goal.Target,next)<100)break;
                path.Add(next);length+=leg;
                if(length>460)break;
            }
        }
        if(path.Count==0 && Walk(at,back) is >78 and <380 && ClearLane(at,back))path.Add(back);
        return path.ToArray();
    }
    private void ReturnToTask(CCSPlayerController p,Progress s,Navigation nav,float now,bool resume) {
        int id=p.Slot;
        bypasses.Remove(id);StopStep(id);nav.Release(id);
        s.Last=Position(p);s.Since=now;s.Retry=now+1.4f;
        s.ImprovedAt=now;s.Closest=Walk(s.Last,s.Goal.Target);
        if(resume && Current(s.Who.Ticket)) {
            if(s.Goal.Rally)nav.Point(id,s.Goal.Target);
            else {
                var sites=Sites();
                var dest=s.Goal.Area==1?sites.A:sites.B;
                if(dest>=0)nav.MoveToSite(id,dest);
            }
            if(nav.IsControlled(id))return;
        }
        assigned.Remove(id);aiControlledSlots.Remove(id);walkProgress.Remove(id);
    }
    private void CheckTravel(CCSPlayerController[] all,CCSGameRules rules) {
        if(Layout() is not {} map || Nav() is not {} nav)return;
        float now=Server.CurrentTime;
        foreach(var (slot,s) in walkProgress.ToArray()) {
            var p=ResolveMember(s.Who);
            if(p==null || TravelGoal(p,map)!=s.Goal) {
                ForgetProgress(slot,p!=null && Intent(p)==0);
                continue;
            }
            if(!bypasses.TryGetValue(slot,out var move))continue;
            if(Fighting(p) || HoldingGrenade(p) || Urgent(rules)){
                ReturnToTask(p,s,nav,now,!Fighting(p)&&!HoldingGrenade(p));continue;
            }
            var at=Position(p);
            bool atRamp=RampCorner(map,p.TeamNum,s.Goal,s.Jam);
            var waypoint=move.Path[move.Index];
            // Finish the turn into Lobby before cutting across the corner.
            // A 70-unit arrival radius can still put the pawn behind the lip.
            bool lobby=(NukeFork(map,p.TeamNum,s.Jam) || LobbyBend(map,p.TeamNum,s.Goal,s.Jam)) && move.Path[^1].Y>-1200;
            bool lobbyTurn=lobby && waypoint.Y>=-720;
            float near=atRamp && move.Index==0 || lobbyTurn?42f:70f;
            bool arrived=atRamp && s.Goal.Area==1 || lobby?
                at.Distance2(waypoint)<near*near && Math.Abs(at.Z-waypoint.Z)<69:
                Distance3(at,waypoint)<near*near;
            // A hop can carry a player past a small cell between checks.
            // A collision can also nudge the Lobby runner onto the next
            // approach cell. Do not send them back into the queue to touch
            // an already-passed waypoint. Never skip a blind turn or floor.
            bool pastEntry=lobby && !lobbyTurn && waypoint.X < -610 && waypoint.Y < -1030 &&
                at.X < -610 && at.Y > waypoint.Y && Math.Abs(at.Z-waypoint.Z)<55;
            if(!arrived && (atRamp && s.Goal.Area==1 || pastEntry) && move.Index+1<move.Path.Length &&
               Walk(at,move.Path[move.Index+1])<84 && Walk(at,waypoint)<144 &&
               ClearLane(at,move.Path[move.Index+1]))arrived=true;
            // A teammate can briefly occupy either end of this doorway.
            // Allow a bounded pause at the turn, retaining all combat exits.
            float stepBudget=lobbyTurn?3.1f:2.35f;
            if(now-move.Started>(move.Path.Length>=6 || lobby?11.2f:7.25f) || !arrived && now-move.StepAt>stepBudget || arrived && move.Index+1==move.Path.Length){
                Logger.LogInformation("path resume slot={Id} clear={Clear} distance={Moved:F0} time={Time:F1} step={Index} goal={Target} at={Where}",
                    slot,arrived,Walk(at,s.Jam),now-move.Started,move.Index,move.Path[move.Index],at);
                ReturnToTask(p,s,nav,now,true);continue;
            }
            if(arrived) {
                bypasses[slot]=move=move with{Index=move.Index+1,StepAt=now};
                nav.Release(slot);
                WalkNear(p,move.Path[move.Index],now+2.20f,false);
                if(!footwork.ContainsKey(slot))nav.Point(slot,move.Path[move.Index]);
            } else {
                if(!footwork.ContainsKey(slot) && now-move.StepAt<stepBudget-.4f){
                    WalkNear(p,move.Path[move.Index],move.StepAt+stepBudget-.15f,false);
                    if(footwork.ContainsKey(slot))nav.Release(slot);
                }
                if(!footwork.ContainsKey(slot) && !nav.IsControlled(slot))nav.Point(slot,move.Path[move.Index]);
            }
        }
        if(Urgent(rules))return;
        // Move the bot on the exit side first. Keep traffic off the ladder
        // before the engine can snap two bodies onto the same step.
        IEnumerable<CCSPlayerController> ordered=all;
        if(ReferenceEquals(map,LayoutNuke))ordered=all.OrderBy(p=> {
            if(!p.IsBot || p.PlayerPawn.Value?.AbsOrigin is not {} at)return 3;
            // At the T approach, first clear the player closest to the open
            // side. A later player otherwise has to walk through them.
            if(p.TeamNum==2 && NukeFork(map,2,Point.At(at)))return (int)at.X;
            if(p.TeamNum!=3 || at.Z is < -490 or > -330 || at.X is <1060 or >1245 || at.Y is < -508 or > -310)return 3;
            return at.Y< -433?0:at.X<1126?1:2;
        });
        foreach(var p in ordered) {
            int id=p.Slot;
            if(!p.IsBot || bypasses.ContainsKey(id))continue;
            if(!nav.IsControlled(id) || TravelGoal(p,map) is not {} goal || Fighting(p) || HoldingGrenade(p)) {
                walkProgress.Remove(id);continue;
            }
            var at=Position(p);
            if(Walk(at,goal.Target)<(goal.Rally?155:245)) {walkProgress.Remove(id);continue;}
            float remaining=Walk(at,goal.Target);
            if(!walkProgress.TryGetValue(id,out var s)) {
                walkProgress[id]=s=new(){Who=MemberOf(p),Goal=goal,Last=at,Back=at,Since=now,
                    ImprovedAt=now,Closest=remaining};
            }
            if(remaining<s.Closest-128) {s.ImprovedAt=now;s.Closest=remaining;}
            if(Distance3(at,s.Last)>=85*85) {
                s.Back=s.Last;s.Last=at;s.Since=now;
                if(s.Tries>0 && Walk(s.Jam,at)>550)s.Tries=0;
            }
            if(now<s.Retry)continue;
            bool crowd=all.Any(m=>m.Slot!=id && m.TeamNum==p.TeamNum && Distance3(at,Position(m))<125*125);
            bool looping=now-s.ImprovedAt>6.5f && (crowd || s.Tries>0 && Walk(s.Jam,at)<170);
            bool fork=s.Tries==0 && (NukeFork(map,p.TeamNum,at) || LobbyBend(map,p.TeamNum,goal,at) ||
                RampCorner(map,p.TeamNum,goal,at) && (crowd || now-s.Since>.85f));
            if(!fork && !looping && !Motionless(at,s.Last,now-s.Since,crowd))continue;
            // Start nearby moves in sequence, allowing the first teammate room to exit.
            bool atDoor=RampCorner(map,p.TeamNum,goal,at);
            // Three bodies arriving at the Lobby turn at once can force
            // the second player back outside. Give the leader time to turn.
            float gap=atDoor?.24f:(NukeFork(map,p.TeamNum,at)||LobbyBend(map,p.TeamNum,goal,at))?1.15f:.58f;
            if(bypasses.Values.Any(v=>now-v.Started<gap && Distance3(v.Job.Jam,at)<160*160 &&
                (!atDoor || (at.Y< -433)==(v.Job.Jam.Y< -433)))) {
                // Yield briefly at a crowded lip. Keep player collision
                // enabled and give control back immediately on contact.
                if(crowd && NukeFork(map,p.TeamNum,at) && !footwork.ContainsKey(id)){
                    WalkNear(p,at,now+.72f,true);
                    if(footwork.TryGetValue(id,out var hold))hold.Queue=true;
                }
                continue;
            }
            if(InQueue(id))StopStep(id);
            var path=Detour(map,p.TeamNum,goal,at,s.Back,s.Tries);
            if(path.Length==0 || s.Tries>=2) {
                Logger.LogInformation("path release slot={Slot} tries={Tries} reason=no progress",id,s.Tries);
                ReturnToTask(p,s,nav,now,false);
                continue;
            }
            s.Jam=at;s.Tries++;
            nav.Release(id);
            bypasses[id]=new(s,path,0,now,now);
            WalkNear(p,path[0],now+2.20f,false);
            if(!footwork.ContainsKey(id))nav.Point(id,path[0]);
            Logger.LogInformation("path detour slot={Id} area={Area} at={X:F0},{Y:F0},{Z:F0} crowded={Crowd} steps={Steps} try={Attempt}",
                id,goal.Area,at.X,at.Y,at.Z,crowd,path.Length,s.Tries);
        }
    }
}
