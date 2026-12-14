using System;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using BotControllerApi;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // de_cache only. These are walking surfaces sampled on the installed map.
    // The two jumps must be supported by real contact reported by the server.
    private static readonly Point LowPad=new(1037,552,1616), HighRun=new(1149,552,1616);
    private enum StackPhase { Approach, Align, First, Balance, Second }
    private sealed class Climb {
        public required Plan Plan;
        public required Member Base,Top;
        public required IBotControllerApi Api;
        public StackPhase Phase;
        public long Lower,Upper,Duck,Jump;
        public int Begin,Since,Steady,Tries;
        public float Elapsed,Check,BestGap=float.MaxValue,Improved;
    }
    private Climb? climb;
    private int lastBoostRound=-99;
    private bool Climbing(int slot)=>climb is {} c && (c.Base.Slot==slot || c.Top.Slot==slot);
    private static bool BoostOrder(Order order)=>order is Order.BoostA or Order.BoostB;
    private string? ClimbDuty(int slot)=>climb is {} c?c.Base.Slot==slot?"山下垫人":c.Top.Slot==slot?"双架上山":null:null;
    private bool BeginClimb(Plan p,Navigation nav,bool requested) {
        if(p.Team!=2 || Server.MapName!="de_cache" || climb!=null || p.Phase!=0 || p.Play is not (Order.DefaultA or Order.DefaultB)
           || Rules() is not {WarmupPeriod:false,FreezePeriod:false,BombPlanted:false} rules ||
           rules.RoundStartTime+rules.RoundTime-Server.CurrentTime<39)return false;
        int round=rules.TotalRoundsPlayed;
        if(!requested && (p.Caller!=0 || round>=lastBoostRound && round-lastBoostRound<2 ||
            Server.CurrentTime-rules.RoundStartTime>6))return false;
        var candidates=p.Roles.Where(k=>k.Value.Job!=Duty.Carry && Alive(k.Key,k.Value,2))
            .Select(k=>Utilities.GetPlayerFromSlot(k.Key)!)
            .Where(b=>Present(b) && !CarriesC4(b) && !Busy(b.Slot) && !Paired(b.Slot) &&
                !Fighting(b) && !HoldingGrenade(b) && NearHome(Position(b)))
            .OrderBy(b=>p.Roles[b.Slot].Job switch {Duty.Lead=>3,Duty.Second=>2,_=>0})
            .ThenBy(b=>Walk(Position(b),LowPad)).ToArray();
        if(candidates.Length<(requested?2:3))return false;
        // Prefer spare map-control roles. A player can explicitly call this
        // with three bot teammates; never borrow the player or the carrier.
        // The decision epoch advances both at round end and at round start.
        // Its parity cannot tell us which rounds are eligible.
        if(!requested && candidates.Length<4 && round>=lastBoostRound && round-lastBoostRound<3)return false;
        try {intelController??=intelControllerCap.Get();} catch {return false;}
        if(intelController==null)return false;
        var low=candidates[0];var high=candidates[1];
        if(intelController.IsLocked(low.Slot,LockKind.All) || intelController.IsLocked(high.Slot,LockKind.All))return false;
        void Route(CCSPlayerController b,Point pad) {
            Withdraw(b.Slot,"cache boost");
            nav.Point(b.Slot,pad);
            assigned[b.Slot]=(2,b.PlayerPawn.Raw,-1);
            if(p.Caller==0)aiControlledSlots.Add(b.Slot);
        }
        Route(low,LowPad);Route(high,HighRun);
        int tick=Server.TickCount;
        climb=new Climb{Plan=p,Base=MemberOf(low),Top=MemberOf(high),Api=intelController,Begin=tick,Since=tick};
        if(!nav.IsControlled(low.Slot) || !nav.IsControlled(high.Slot)){EndClimb("导航不可用",true);return false;}
        lastBoostRound=round;
        Track(2,"队内协同","双架上山",ReportName(low)+" 垫 "+ReportName(high),2);
        TeamPrompt(2,"双架上山",ReportName(low)+" 垫 "+ReportName(high),3);
        Logger.LogInformation("cache boost start low={Base} high={Top} forced={Forced}",low.Slot,high.Slot,requested);
        return true;
        static bool NearHome(Point pos)=>pos.X>975 && pos.Y is >-980 and <1450 && Math.Abs(pos.Z-1616)<88;
    }
    private static void ClearClimbInput(Climb c){
        if(c.Lower>0)c.Api.CancelUsercmdMovement(c.Base.Slot,c.Lower);
        if(c.Upper>0)c.Api.CancelUsercmdMovement(c.Top.Slot,c.Upper);
        if(c.Duck>0)c.Api.CancelUsercmdInjection(c.Base.Slot,c.Duck);
        if(c.Jump>0)c.Api.CancelUsercmdInjection(c.Top.Slot,c.Jump);
        c.Lower=c.Upper=c.Duck=c.Jump=0;
    }
    private void EndClimb(string why,bool resume,bool success=false) {
        if(climb is not {} c)return;
        climb=null;ClearClimbInput(c);
        var p=c.Plan;
        bool same=plans.TryGetValue(2,out var active) && active==p && p.Phase==0 && !betweenRounds && c.Base.Ticket.Round==iglEpoch && c.Base.Ticket.Call==callVersion[2];
        foreach(var who in new[]{c.Base,c.Top}){
            if(!Current(who.Ticket) || !assigned.TryGetValue(who.Slot,out var old) || old.Pawn!=who.Pawn)continue;
            if(navigation is not {} nav)continue;
            nav.Release(who.Slot);assigned.Remove(who.Slot);aiControlledSlots.Remove(who.Slot);
            if(!resume || !same || ResolveMember(who) is not {} b || !IsAvailableBot(b) || Fighting(b) ||
                HoldingGrenade(b) || CarriesC4(b) || Busy(who.Slot) || !p.Roles.TryGetValue(who.Slot,out var role))continue;
            role.Waiting=false;
            if(success && who==c.Top) {
                role.Rally=Position(b);role.Job=Duty.Watch;role.Area=0;role.Lane=0;role.OnHill=true;
                Hold(p,nav,b.Slot,role);
                // BotNav.Hold alone can immediately walk off the narrow ridge.
                // Borrow movement only, until contact, a new call or a short dwell.
                StopStep(b.Slot);
                footwork[b.Slot]=new(){Who=who,Api=c.Api,To=role.Rally.Value,Waiting=true,Hill=true,
                    End=Math.Min(Server.CurrentTime+8.5f,p.Deadline)};
            }
            else if(role.Rally is {} point)Approach(p,nav,b.Slot,role,point);
            else SendSite(p,nav,b.Slot,role,role.B);
            if(p.Caller==0 && nav.IsControlled(b.Slot))aiControlledSlots.Add(b.Slot);
        }
        if(resume && same){
            if(success) {
                Track(2,"队内协同","已上山","中路高台到位，垫人队员归队",2);
                TeamPrompt(2,"双架完成","已上山，垫人队员归队",3);
            }
            else Track(2,"队内协同","取消双架",why,2);
            ReportRoles(p);
        }
        Logger.LogInformation("cache boost end success={Success} why={Why} phase={Phase} age={Age:F1}",success,why,c.Phase,c.Elapsed);
    }
    private static bool ClimbDrive(Climb c,CCSPlayerController player,ref long token,float x,float y,float speed,float scale=42) {
        var pawn=player.PlayerPawn.Value!;
        var at=pawn.AbsOrigin!;
        float dx=x-at.X,dy=y-at.Y;
        if(dx*dx+dy*dy<78*78 && (pawn.Flags&1)!=0) {
            dx-=pawn.AbsVelocity.X*.061f;dy-=pawn.AbsVelocity.Y*.061f;
        }
        float span=MathF.Sqrt(dx*dx+dy*dy);
        float k=span<=4?0:Math.Clamp(span/scale,.75f,Math.Max(.76f,speed))/span;
        float yaw=pawn.EyeAngles.Y*MathF.PI/180f;
        float f=(dx*MathF.Cos(yaw)+dy*MathF.Sin(yaw))*k, l=(-dx*MathF.Sin(yaw)+dy*MathF.Cos(yaw))*k;
        if(token>0)return c.Api.UpdateUsercmdMovement(player.Slot,token,f,l);
        if(!c.Api.SetReplayPawn(player.Slot,pawn.Handle))return false;
        token=c.Api.StartUsercmdMovement(player.Slot,f,l);
        return token>0;
    }
    private void TickClimb() {
        if(climb is not {} c)return;
        try { RunClimb(c); }
        catch(Exception ex) {EndClimb("动作取消",true);Logger.LogWarning(ex,"cache boost stopped");}
    }
    private void RunClimb(Climb c) {
        int t=Server.TickCount,age=t-c.Begin,elapsed=t-c.Since;
        // OnMapEnd also calls EndClimb. Engine globals may have already been
        // destroyed there. Cache timing while the map is still alive.
        c.Elapsed=age*Server.TickInterval;
        float now=Server.CurrentTime;
        if(!Current(c.Base.Ticket) || !Current(c.Top.Ticket) || c.Plan.Phase!=0 || !plans.TryGetValue(2,out var active) ||
            active!=c.Plan || Server.MapName!="de_cache" || pending.ContainsKey(2) || Nav() is not {} nav) {
            EndClimb("改令",false);return;
        }
        if(ResolveMember(c.Base) is not {} low || ResolveMember(c.Top) is not {} high || !IsAvailableBot(low) || !IsAvailableBot(high) ||
            !Present(low) || !Present(high) || !c.Plan.Roles.ContainsKey(low.Slot) || !c.Plan.Roles.ContainsKey(high.Slot)){
            EndClimb("队员变化",true);return;
        }
        var a=low.PlayerPawn.Value!;var b=high.PlayerPawn.Value!;
        if(Fighting(low) || Fighting(high) || Busy(low.Slot) || Busy(high.Slot) ||
            a.BlindUntilTime>now || b.BlindUntilTime>now || HoldingGrenade(low) || HoldingGrenade(high)){
            EndClimb("接触或另有任务",true);return;
        }
        if(now>=c.Check) {
            c.Check=now+.12f;
            float seconds=age*Server.TickInterval;
            float gap=Math.Max(Walk(Position(low),LowPad),Walk(Position(high),HighRun));
            if(gap+18<c.BestGap){c.BestGap=gap;c.Improved=now;}
            bool closing=gap<365 && now-c.Improved<.95f;
            bool expired=c.Phase==StackPhase.Approach ? seconds>17 && (!closing || seconds>20f) : seconds>23.7f;
            if(BotsStopped() || Rules() is not {WarmupPeriod:false,FreezePeriod:false,BombPlanted:false} ||
                now+1.2f>=c.Plan.Deadline || expired || CarriesC4(low) || CarriesC4(high) ||
                c.Api.IsLocked(low.Slot,LockKind.All) || c.Api.IsLocked(high.Slot,LockKind.All)){
                EndClimb("超时或任务切换",true);return;
            }
        }
        var lo=Position(low);var hi=Position(high);
        bool grounded=(b.Flags&1)!=0;
        void Enter(StackPhase s) {
            c.Phase=s;c.Since=t;c.Steady=0;
            Logger.LogInformation("cache boost phase={State} t={Age} lo={Lo} hi={Hi} place={Place}",s,age,lo,hi,b.LastPlaceName);
        }
        bool Near(Point x,Point y,float d)=>x.Distance2(y)<d*d;
        if(c.Phase==StackPhase.Approach) {
            // Let the normal pathfinder handle the yard. Walk the last few steps
            // only in clear space on the correct floor.
            if(c.Lower==0 && c.Upper==0 && age%4!=0)return;
            bool WalkIn(CCSPlayerController p,Point here,Point goal,ref long token) {
                // A low prop at x=1248,y=532 clips a player even when the
                // centre ray is clear. Keep two lanes around its outside edge.
                float corridor=p.Slot==low.Slot?638f:585f;
                var way=here.X>1196f?new Point(Math.Max(1150f,here.X-93),corridor,1608):goal;
                if(here.X>1275f && here.Y<565f)way=new Point(Math.Max(here.X-18f,1298f),corridor+15,1608);
                if(token==0) {
                    if(!Near(here,goal,390) || Math.Abs(here.Z-goal.Z)>29 || !ClearLane(here,way)) {
                        if(!nav.IsControlled(p.Slot) || age%96==0)nav.Point(p.Slot,goal);
                        return true;
                    }
                    nav.Hold(p.Slot);
                }
                return ClimbDrive(c,p,ref token,way.X,way.Y,.92f,52);
            }
            if(!WalkIn(low,lo,LowPad,ref c.Lower) || !WalkIn(high,hi,HighRun,ref c.Upper)){
                EndClimb("无法就位",true);return;
            }
            if(c.Lower==0 || c.Upper==0 || !Near(lo,LowPad,45) || !Near(hi,HighRun,42) ||
                (a.Flags&1)==0 || !grounded)return;
            Enter(StackPhase.Align);return;
        }
        if(Math.Abs(lo.Z-LowPad.Z)>22 || !Near(lo,LowPad,67) || !Near(hi,LowPad,338)) {
            EndClimb("站位偏移",true);return;
        }
        if(!ClimbDrive(c,low,ref c.Lower,LowPad.X,LowPad.Y,.42f,35)){
            EndClimb("动作受阻",true);return;
        }
        bool RunTo(float x,float y,float speed=1) {
            if(ClimbDrive(c,high,ref c.Upper,x,y,speed))return true;
            EndClimb("起跳受阻",true);return false;
        }
        void Retry() {
            if(c.Tries>=2){EndClimb("落脚失败",true);return;}
            if(c.Jump>0)c.Api.CancelUsercmdInjection(c.Top.Slot,c.Jump);
            if(c.Duck>0)c.Api.CancelUsercmdInjection(c.Base.Slot,c.Duck);
            c.Jump=c.Duck=0;Enter(StackPhase.Align);
        }
        bool onBack=grounded && Near(lo,hi,34) && hi.Z-lo.Z is >=49 and <=77;
        switch(c.Phase) {
            case StackPhase.Align:
                if(!RunTo(HighRun.X,HighRun.Y,.67f))return;
                if(elapsed>140){EndClimb("未对齐",true);return;}
                if(!Near(lo,LowPad,9) || !Near(hi,HighRun,10) || !grounded || (a.Flags&1)==0) {c.Steady=0;break;}
                if(c.Duck==0)c.Duck=c.Api.InjectUsercmd(low.Slot,(ulong)PlayerButtons.Duck,2250);
                if(c.Duck<=0){EndClimb("下蹲未就绪",true);return;}
                if(++c.Steady>=10 && a.ViewOffset.Z<56){++c.Tries;Enter(StackPhase.First);}
                break;
            case StackPhase.First:
                if(!RunTo(1031,552))return;
                // The lower lip starts 8 units below the supporting player.
                // A walking bot must take off later than one running at full speed.
                float pace=Math.Max(0,-b.AbsVelocity.X);
                float jumpGap=Math.Clamp(31f+.255f*pace,54f,84f);
                if(c.Jump==0 && grounded && hi.X-lo.X<=jumpGap && hi.X-lo.X>38 && Math.Abs(hi.Y-lo.Y)<18) {
                    c.Jump=c.Api.InjectUsercmd(high.Slot,(ulong)PlayerButtons.Jump,55);
                    Logger.LogDebug("cache climb approach speed={Speed} gap={Gap}",pace,hi.X-lo.X);
                }
                if(onBack && c.Jump>0){
                    c.Api.CancelUsercmdInjection(low.Slot,c.Duck);c.Duck=0;
                    c.Api.CancelUsercmdInjection(high.Slot,c.Jump);c.Jump=0;
                    Enter(StackPhase.Balance);
                }else if(elapsed>82)Retry();
                break;
            case StackPhase.Balance:
                if(!RunTo(1031,552,.55f))return;
                if(!onBack){if(elapsed>18)Retry();return;}
                if(++c.Steady>=21 && Near(lo,hi,17) && Math.Abs(b.AbsVelocity.Y)<36 && Math.Abs(hi.Y-552)<8){
                    c.Jump=c.Api.InjectUsercmd(high.Slot,(ulong)PlayerButtons.Jump,60);
                    if(c.Jump<=0){EndClimb("未能二跳",true);return;}
                    Enter(StackPhase.Second);
                }else if(elapsed>65)Retry();
                break;
            case StackPhase.Second:
                // Keep lateral error small on the sloped lip. The transition
                // to the broad roof is open only after the first ridge.
                float y=hi.X>918?554:625;
                float x=hi.X>918?hi.X-(Math.Abs(hi.Y-y)>17?18:54):887;
                if(!RunTo(x,y))return;
                if(grounded && hi.Z>=1790 && hi.X<=914 && hi.Y>=599 && b.LastPlaceName=="Boost"){
                    if(++c.Steady>=5)EndClimb("高台到位",true,true);
                } else {
                    c.Steady=0;
                    if(elapsed>171 && hi.Z>1700)EndClimb("高台边缘",true);
                    else if(elapsed>171 || elapsed>13 && grounded && hi.Z<1661)Retry();
                }
                break;
        }
    }
}
