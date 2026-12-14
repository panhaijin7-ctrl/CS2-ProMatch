using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using BotControllerApi;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // Confirming a site can start the pickup while the near pair is already
    // at the last doorway. Let the far side travel, and wait only up front.
    private sealed record CarryWindow(Receipt Order,Point Finish,float Begin,float Limit,HashSet<int> Front);
    private CarryWindow? collection;
    private bool WaitsForCarry(int slot)=>collection is {} g && Current(g.Order) &&
        g.Front.Contains(slot) && waitingWave.ContainsKey(slot);
    private static float LeadAllowance(float separation,float left) =>
        left<27 || separation<675 ? 0 : Math.Clamp((separation-500)/210f,2.25f,6.5f);
    private void WaitForPickup(CCSPlayerController[] group,bool toB) {
        if(reserve is not {Collect:true,Stored:>0} r || r.Site!=(toB?2:1) || droppedC4FetcherSlot<0 ||
           group.Length==0 || Rules() is not {BombPlanted:false} rules || Layout() is not {} map)return;
        var at=toB?map.B.Center:map.A.Center;
        var there=group.Where(p=>waitingWave.ContainsKey(p.Slot) && Present(p) && !Fighting(p) &&
            !HoldingGrenade(p) && Walk(Position(p),at)<1425 && !p.PlayerPawn.Value!.InBombZone).ToArray();
        if(there.Length==0)return;
        var side=LivePlayers().Where(t=>t.TeamNum==2 && Present(t)).ToArray();
        if(side.Length<3 || side.Any(t=>t.IsBot?Fighting(t) && Walk(Position(t),at)<1100:Walk(Position(t),at)<720))return;
        float now=Server.CurrentTime;
        float span=Walk(r.Floor,at)-there.Min(p=>Walk(Position(p),at));
        float limit=LeadAllowance(span,rules.RoundStartTime+rules.RoundTime-now);
        if(limit<=0)return;
        collection=new CarryWindow(Stamp(2),at,now,now+limit,there.Select(b=>b.Slot).ToHashSet());
        executeUtilityUntil.Remove(2);
        Track(2,"队内协同","前点等包","近端暂缓，远端先转，接敌立即解除",there.Length);
        Logger.LogInformation("sync carry start fronts={Count} limit={Delay:F1} gap={Gap:F0}",there.Length,limit,span);
    }
    private void CheckPickupPace(float now,bool urgent,CCSGameRules game) {
        if(collection is not {} window)return;
        if(!Current(window.Order) || game.BombPlanted || waitingWave.Count==0 || pending.ContainsKey(2)) {
            collection=null;return;
        }
        var group=LivePlayers().Where(t=>t.TeamNum==2 && Present(t)).ToArray();
        var front=group.Where(t=>WaitsForCarry(t.Slot)).ToArray();
        var carrier=group.FirstOrDefault(CarriesC4);
        float Range(CCSPlayerController p)=>Walk(Position(p),window.Finish);
        string? release=urgent || game.RoundStartTime+game.RoundTime-now<24?"时间紧":
            front.Length==0 || group.Length<3?"人数变化":now>=window.Limit?"等待到时":
            group.Any(t=>t.PlayerPawn.Value!.InBombZone || !t.IsBot && (CarriesC4(t) || Range(t)<720))?"队友已推进":
            group.Any(t=>t.IsBot && Fighting(t) && (WaitsForCarry(t.Slot) || Range(t)<1050 || CarriesC4(t)))?"接触":
            carrier!=null && Range(carrier)-front.Min(Range)<=810?"带包人接近":
            carrier==null && (droppedC4FetcherSlot<0 || reserve==null)?"改派取包":null;
        if(release==null)return;
        collection=null;
        if(!urgent && release is "带包人接近" or "等待到时"){
            foreach(var p in front) {
                var wave=waitingWave[p.Slot];
                // Keep a small gap between teammates when their old release
                // times have both passed during the pickup.
                float ready=now+Math.Clamp((wave.Due-window.Begin)*.22f,0,.55f);
                waitingWave[p.Slot]=wave with{Due=ready,Latest=ready+.72f};
            }
        }
        if(formations.TryGetValue(2,out var pair))formations[2]=pair with{Until=now+4.5f};
        TriggerExecuteUtilityWindow(2,6.5f);
        Logger.LogInformation("sync carry release seconds={Delay:F2} reason={Reason}",now-window.Begin,release);
    }

    // The drop uses a pawn ticket. Once stored, the item follows its plan until collection.
    private sealed class Reserve {
        public required Plan Setup;
        public required Member Keeper;
        public Member? Collector;
        public int LastRunner=-1;
        public float SkipUntil;
        public required uint Item;
        public required Point Origin;
        public Point Floor,Lookout;
        public float Sent,Stored,JamSince;
        public int ExitSteps;
        public float LastExit;
        public bool Collect;
        public int Site;
    }
    private Reserve? reserve;
    private bool triedReserve;
    private bool Keeping(int slot) => reserve is {Stored:0,Collect:false} r && r.Keeper.Slot==slot &&
        Current(r.Keeper.Ticket);
    private bool HoldingReserve(Plan p) => reserve is {Stored:>0,Collect:false} r &&
        r.Setup==p && p.Phase==0 && !betweenRounds && plans.GetValueOrDefault((byte)2)==p;
    private bool ReserveRisk(Point at,float now) =>
        seen.Any(k=>k.Key.Side==2 && now-k.Value.Time<=VisualMemory && Walk(k.Value.At,at)<1120) ||
        heard.Any(k=>k.Key.Side==2 && now-k.Value.Time<=SoundMemory && Walk(k.Value.At,at)<670);
    private bool HomeFloor(Point at) {
        saveSpawnT??=Spawns(2);
        return saveSpawnT.Any(s=>Math.Abs(s.Z-at.Z)<100 && Walk(at,s)<365) &&
            (defenseA is not {} a || Walk(a,at)>990) && (defenseB is not {} b || Walk(b,at)>990);
    }
    private static bool CanReserve(Order play,int alive,float left,float age) =>
        play is Order.DefaultA or Order.DefaultB && alive>=3 && left>63 && age is >=0 and <7;
    // At the Dust II spawn ramp, two independent trials put the item at
    // (-333,-737), directly underneath the players leaving for mid and long.
    private static bool DustExit(Point p)=>Server.MapName=="de_dust2" && p.X is > -481 and < -190 && p.Y is > -816 and < -550;
    private void PrepareReserve(Plan plan,Navigation nav) {
        if(plan.Team!=2 || reserve!=null || triedReserve || plan.Phase!=0 ||
            Rules() is not {WarmupPeriod:false,FreezePeriod:false,BombPlanted:false} rules)return;
        float now=Server.CurrentTime;
        var side=LivePlayers().Where(p=>p.TeamNum==2 && Present(p)).ToArray();
        float left=rules.RoundStartTime+rules.RoundTime-now,age=now-rules.RoundStartTime;
        if(!CanReserve(plan.Play,side.Length,left,age) &&
           !CautiousRoute(plan.Play,plan.Caller!=0,side.Length,left,age,iglHistory))return;
        var carrier=side.FirstOrDefault(p=>p.IsBot && CarriesC4(p));
        if(carrier==null || !plan.Roles.TryGetValue(carrier.Slot,out var role) || role.Job!=Duty.Carry ||
            !AllowsObjective(carrier.Slot) || Busy(carrier.Slot) || Fighting(carrier) || Arming())return;
        var item=Utilities.FindAllEntitiesByDesignerName<CC4>("weapon_c4")
            .FirstOrDefault(c=>c.IsValid && c.OwnerEntity.Raw==carrier.PlayerPawn.Raw);
        var pt=Position(carrier);
        if(item==null || !HomeFloor(pt) || ReserveRisk(pt,now) ||
            !side.Any(p=>p.Slot!=carrier.Slot && Walk(pt,Position(p))<590 && SharedLevel(pt,Position(p))))return;
        try {intelController??=intelControllerCap.Get();} catch {return;}
        if(intelController==null)return;
        triedReserve=true;
        reserve=new Reserve{Setup=plan,Keeper=MemberOf(carrier),Item=item.EntityHandle.Raw,Origin=pt};
        nav.Hold(carrier.Slot);
        // Prefer a nearby spawn on this floor. The open side of the Dust II
        // exit has three extra pads sampled from actual ground positions.
        var friends=side.Where(p=>p.Slot!=carrier.Slot).Select(Position).ToArray();
        var center=Layout()?.Pivot;
        float Space(Point v)=>friends.Min(f=>Walk(f,v))-.32f*Walk(pt,v)+
            (center is {} mid ? .55f*(Walk(v,mid)-Walk(pt,mid)) : 0);
        var pads=saveSpawnT!.Where(v=>Math.Abs(v.Z-pt.Z)<56 && Walk(v,pt)<211)
            .Select(v=>v with{Z=pt.Z}).Where(v=>!DustExit(v));
        if(Server.MapName=="de_dust2" && pt.X> -580) {
            var back=new[]{new Point(-436,-854,95),new Point(-416,-842,92),new Point(-397,-841,87)};
            pads=back.Where(v=>Walk(pt,v)<214 && Math.Abs(v.Z-pt.Z)<67 && HomeFloor(v) &&
                friends.All(t=>Walk(v,t)>66)).Concat(pads);
        }
        reserve.Lookout=pads.Append(pt).OrderByDescending(v=>Space(v)-(DustExit(v)?1000:0))
            .First(v=>v==pt||ClearLane(pt,v));
        StandOff(reserve,carrier,now);
        Logger.LogInformation("flag stash prepare slot={Slot} play={Play}",carrier.Slot,plan.Play);
    }
    private void ResumeRear(Reserve r,Navigation nav) {
        var plan=r.Setup;
        if(ResolveMember(r.Keeper) is not {} p || !Present(p) || plan.Phase!=0 || plans.GetValueOrDefault((byte)2)!=plan ||
           !plan.Roles.TryGetValue(p.Slot,out var role) || Busy(p.Slot))return;
        role.Waiting=false; role.NextCheck=0;
        if(Fighting(p)){nav.Release(p.Slot);assigned.Remove(p.Slot);aiControlledSlots.Remove(p.Slot);return;}
        if(role.Rally is {} pt)Approach(plan,nav,p.Slot,role,pt);
        else SendSite(plan,nav,p.Slot,role,plan.FinalB);
    }
    private Point? FindStand(Point at,CCSPlayerController bot,CCSPlayerController[] players) {
        // Use a nearby ally's observed path, with room for a run off the item.
        // If the space has not opened yet, wait for the other players to pass.
        foreach(var other in players.Where(t=>t.TeamNum==2 && t.Slot!=bot.Slot && Present(t))
            .Select(Position).Where(t=>Walk(at,t)>200 && Math.Abs(t.Z-at.Z)<93).OrderBy(t=>Walk(at,t))){
            float k=Math.Min(1f,225f/Walk(at,other));
            var goal=new Point(at.X+(other.X-at.X)*k,at.Y+(other.Y-at.Y)*k,at.Z+(other.Z-at.Z)*k);
            if(ClearLane(at,goal))return goal;
        }
        return null;
    }
    // Only position the carrier while actually putting the item down.
    private void StandOff(Reserve r,CCSPlayerController p,float now) {
        if(intelController==null || !Keeping(p.Slot) || footwork.ContainsKey(p.Slot) ||
           !ClearLane(Position(p),r.Lookout))return;
        footwork[p.Slot]=new(){Who=r.Keeper,To=r.Lookout,End=now+1.8f,Api=intelController,Waiting=true,Stowing=true};
    }
    private void JoinDefault(Reserve r,Navigation nav) {
        if(footwork.TryGetValue(r.Keeper.Slot,out var move) && move.Stowing && move.Who==r.Keeper)
            StopStep(r.Keeper.Slot);
        if(ResolveMember(r.Keeper) is not {} p || !Present(p) || !AllowsObjective(p.Slot) ||
           r.Setup.Phase!=0 || plans.GetValueOrDefault((byte)2)!=r.Setup ||
           !r.Setup.Roles.TryGetValue(p.Slot,out var role) || role.Pawn!=r.Keeper.Pawn)return;
        role.Job=Duty.Link;
        role.Lead=false;
        role.ArrivalHandled=false;
        // On Dust II default B the mid pair already has two players. A third
        // at top mid backs into the player on short and leaves nobody in tunnels.
        if(r.Setup.Play==Order.DefaultB && Layout()==LayoutDust && role.Lane==3 &&
           r.Setup.Roles.Any(t=>t.Value.Lane==4 && t.Value.Job==Duty.Watch && Alive(t.Key,t.Value,2))) {
            role.Lane=4;role.Rally=LayoutDust.Deep[3];
        }
        // Stay on the chosen lane behind the partner, with room to move.
        // Prefer an established walkable point, not an interpolated point in a wall.
        if(Layout() is {} map && role.Lane>=1 && role.Lane<=map.Trails.Length && role.Rally is {} rally) {
            var support=map.Trails[role.Lane-1].Where(a=>Walk(a,r.Floor)>720 &&
                Walk(a,rally)>260 && Walk(a,rally)<850 && Walk(a,r.Floor)+125<Walk(rally,r.Floor) &&
                !r.Setup.Roles.Values.Any(s=>s!=role && s.Rally is {} goal && Walk(goal,a)<130))
                .OrderBy(a=>Math.Abs(Walk(a,rally)-475)).Select(a=>(Point?)a).FirstOrDefault();
            if(support!=null)role.Rally=support;
        }
        ResumeRear(r,nav);
        ReportRoles(r.Setup);
        Logger.LogInformation("flag support slot={Slot} lane={Lane} range={Range:F0}",
            p.Slot,role.Lane,role.Rally is {} at?Walk(at,r.Floor):0);
    }
    // Let a crossing teammate take one short step around the physical item.
    // Keep native pickup intact, even for a player who changes their mind.
    private bool MayPassReserve(CCSPlayerController p,float now) =>
        reserve is {Stored:>0,Collect:false} r && p.TeamNum==2 &&
        Present(p) && p.IsBot && !Paired(p.Slot) && !Busy(p.Slot) &&
        !waitingWave.ContainsKey(p.Slot) && !pending.ContainsKey(2) && !safeRotates.ContainsKey(p.Slot) &&
        assigned.ContainsKey(p.Slot) && r.Setup.Phase==0 && plans.GetValueOrDefault((byte)2)==r.Setup &&
        r.Setup.Roles.TryGetValue(p.Slot,out var role) && role.Pawn==p.PlayerPawn.Raw &&
        !role.OnHill && !role.Waiting && p.PlayerPawn.Value!.BlindUntilTime<=now;
    private static bool SameFloorStep(Point from,Point pad) {
        if(!ClearLane(from,pad))return false;
        try {
            // A clear horizontal trace alone does not rule out a step off a ledge.
            foreach(float d in new[]{.5f,1f}){
                float x=from.X+d*(pad.X-from.X),y=from.Y+d*(pad.Y-from.Y);
                var h=Trace.TraceEndShape(new Vector(x,y,from.Z+24),new Vector(x,y,from.Z-48),
                    options:new TraceOptions{InteractsWith=Masks.SolidBrushOnly});
                if(h.Fraction is <.035f or >=.995f)return false;
            }
            return true;
        } catch{return false;}
    }
    private void GiveReserveSpace(CCSPlayerController[] players,Point at,float now) {
        if(intelController==null)return;
        foreach(var bot in players) {
            if(bot.TeamNum!=2 || !bot.IsBot || footwork.ContainsKey(bot.Slot) || !Present(bot))continue;
            var from=Position(bot);
            float x=at.X-from.X,y=at.Y-from.Y;
            if(x*x+y*y>210*210 || Math.Abs(at.Z-from.Z)>61 || !MayPassReserve(bot,now) ||
               Fighting(bot) || HoldingGrenade(bot) || intelController.IsLocked(bot.Slot,LockKind.All))continue;
            var pawn=bot.PlayerPawn.Value!;
            if((pawn.Flags&1)==0 || pawn.MoveType==MoveType_t.MOVETYPE_LADDER)continue;
            var v=pawn.AbsVelocity;
            float speed=MathF.Sqrt(v.X*v.X+v.Y*v.Y);
            if(speed<55)continue;
            float fx=v.X/speed,fy=v.Y/speed;
            float ahead=fx*x+fy*y,offset=fx*y-fy*x;
            if(ahead<=0 || ahead>speed*.88f+12 || Math.Abs(offset)>69)continue;
            float along=Math.Clamp((ahead-46)*1.16f,0,149);
            float side=offset>=0?-1:1;
            for(int n=0;n<2;n++,side=-side) {
                float lateral=offset+side*109;
                if(n==1 && Math.Abs(offset)>18)break; // never steer across the item
                var goal=new Point(from.X+fx*along-fy*lateral,from.Y+fy*along+fx*lateral,from.Z);
                if(players.Any(t=>t.TeamNum==2 && t.Slot!=bot.Slot && Walk(Position(t),goal)<62) ||
                   !SameFloorStep(from,goal))continue;
                footwork[bot.Slot]=new(){Who=MemberOf(bot),To=goal,Api=intelController,Waiting=true,
                    AvoidReserve=true,End=now+.74f};
                Logger.LogInformation("flag stash sidestep slot={Slot} ahead={Ahead:F0} offset={Offset:F0}",bot.Slot,ahead,offset);
                break;
            }
        }
    }
    // If the keeper is blocking a spawn exit, holding still can also pin the
    // next teammate in place. Allow one more short step if the teammate
    // followed us onto the new pad. Keep the original overall timeout.
    private bool GiveExitSpace(Reserve r,CCSPlayerController bot,CCSPlayerController[] team,float now) {
        var at=Position(bot);
        var other=team.Where(p=>p.TeamNum==2 && p.Slot!=bot.Slot && Present(p))
            .Select(Position).OrderBy(t=>Walk(at,t)).ToArray();
        if(other.Length==0 || Walk(other[0],at)>74){r.JamSince=0;return false;}
        if(r.JamSince==0)r.JamSince=now;
        if(r.ExitSteps>=2 || now-r.JamSince<.24f || (bot.PlayerPawn.Value!.Flags&1)==0 ||
            r.ExitSteps>0 && (now-r.LastExit<.78f || now-r.Setup.Started>4.65f ||
                              Walk(at,r.Lookout)>42 || now-r.JamSince>1.5f))return false;
        var near=other[0];
        float angle=MathF.Atan2(at.Y-near.Y,at.X-near.X);
        var main=Layout()?.Pivot;
        var options=new List<(Point Goal,Point Edge,float Score)>();
        foreach(float turn in new[]{1.57f,-1.57f,1.08f,-1.08f,1.96f,-1.96f})
        foreach(float length in new[]{107f,82f}){
            float dx=MathF.Cos(angle+turn),dy=MathF.Sin(angle+turn);
            Point Offset(float n)=>new(at.X+n*dx,at.Y+n*dy,at.Z);
            var pad=Offset(length);
            if(DustExit(pad) || !HomeFloor(pad) || ReserveRisk(pad,now))continue;
            float gap=other.Min(t=>Walk(t,pad));
            if(gap<88 || other.Any(t=>Walk(t,Offset(length*.5f))<42))continue;
            float rear=main is {} mid ? Walk(pad,mid)-Walk(at,mid) : 0;
            options.Add((pad,Offset(length+17),gap+.25f*rear));
        }
        foreach(var o in options.OrderByDescending(v=>v.Score)){
            if(!SameFloorStep(at,o.Edge) || !SameFloorStep(at,o.Goal))continue;
            if(footwork.TryGetValue(bot.Slot,out var move) && !move.Stowing)return false;
            StopStep(bot.Slot);
            r.ExitSteps++;
            r.LastExit=now;
            r.JamSince=now;
            r.Lookout=o.Goal;
            StandOff(r,bot,now);
            Logger.LogInformation("flag stash clear exit slot={Slot} from={At} pad={To}",bot.Slot,at,o.Goal);
            return true;
        }
        return false;
    }
    private static bool CorrectItem(CCSPlayerController p, CC4 item) =>
        item is {IsValid:true,StartedArming:false} && item.OwnerEntity.Raw==p.PlayerPawn.Raw &&
        p.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value is {IsValid:true,DesignerName:"weapon_c4"} actual &&
        actual.EntityHandle.Raw==item.EntityHandle.Raw && actual.OwnerEntity.Raw==p.PlayerPawn.Raw;
    // A second player can still be a full second behind the first one out.
    // Use the teammate's actual horizontal motion, including a short jump.
    private static bool WillCrossHome(float x,float y,float height,float vx,float vy) {
        float speed2=vx*vx+vy*vy;
        if(speed2<70*70 || Math.Abs(height)>91 || x*x+y*y>440*440)return false;
        float closest=-(x*vx+y*vy)/speed2;
        if(closest<=0 || closest>1.65f)return false;
        float a=x+vx*closest,b=y+vy*closest;
        return a*a+b*b<=105*105;
    }
    private void TryPutDown(Reserve r,CCSPlayerController bot,CC4 c4,Navigation nav,CCSGameRules rules,CCSPlayerController[] players,float now) {
        float age=now-r.Setup.Started;
        var body=bot.PlayerPawn.Value!;
        var at=Position(bot);
        // An uneven spawn can put the carrier in midair for several ticks.
        // Wait for ground before checking the actual floor. Never drop in flight.
        if(r.Sent==0 && !Fighting(bot) && !c4.StartedArming && !body.InBombZone &&
           (age<1.25f || age<3f && ((body.Flags&1)==0 || !HomeFloor(at) && Walk(at,r.Origin)<355)))return;
        bool safe=age<5.9f && r.Sent==0 && !Fighting(bot) && !HoldingGrenade(bot) && !body.InBombZone &&
            !body.IsDefusing && body.BlindUntilTime<=now && !c4.StartedArming && AllowsObjective(bot.Slot) &&
            rules.RoundStartTime+rules.RoundTime-now>60 && !ReserveRisk(at,now) && HomeFloor(at) &&
            players.Count(p=>p.TeamNum==2 && Present(p))>=3 &&
            players.Any(p=>p.TeamNum==2 && p.Slot!=bot.Slot && Walk(at,Position(p))<800) &&
            intelController!=null && !intelController.IsLocked(bot.Slot,LockKind.All);
        if(!safe) {
            if(r.Sent>0 && now-r.Sent<.55f)return;
            reserve=null;ResumeRear(r,nav);
            Logger.LogInformation("flag stash skipped slot={Slot} age={Age} home={Home} busy={Busy} fight={Fight} grenade={Grenade} nearby={Near}",bot.Slot,age,HomeFloor(at),intelController?.IsLocked(bot.Slot,LockKind.All),Fighting(bot),HoldingGrenade(bot),players.Count(t=>t.TeamNum==2 && t.Slot!=bot.Slot && Walk(Position(t),at)<182));return;
        }
        if(GiveExitSpace(r,bot,players,now))return;
        if(r.JamSince>0 && now-r.JamSince>1.5f) {
            reserve=null;ResumeRear(r,nav);
            Logger.LogInformation("flag stash skipped slot={Slot} reason=congested exit",bot.Slot);
            return;
        }
        StandOff(r,bot,now);
        // Later in the exit, a teammate already moving away is safe. A
        // stationary player, a projected crossing or a close neighbour is not.
        bool Crossing(CCSPlayerController other) {
            if(other.TeamNum!=2 || other.Slot==bot.Slot)return false;
            var feet=Position(other);
            float d=Walk(feet,at);
            if(d>450 || other.PlayerPawn.Value is not {} friend)return false;
            var v=friend.AbsVelocity;
            if(d>182)return WillCrossHome(feet.X-at.X,feet.Y-at.Y,feet.Z-at.Z,v.X,v.Y);
            if(d<93 || age<2.5f)return true;
            return ((feet.X-at.X)*v.X+(feet.Y-at.Y)*v.Y)<d*48;
        }
        if(age<1.5f || DustExit(at) || (body.Flags&1)==0 || players.Any(Crossing) ||
            FindStand(at,bot,players) is not {} stand)return;
        if(!CorrectItem(bot,c4)) {
            if(!intelController!.SetReplayPawn(bot.Slot,body.Handle))return;
            intelController.SwitchBotWeapon(bot.Slot,49);
        }
        if(!CorrectItem(bot,c4) || !IsAvailableBot(bot) || !Present(bot))return;
        r.Origin=at;r.Sent=now;r.Lookout=stand;
        bot.DropActiveWeapon();
        StopStep(bot.Slot);nav.Point(bot.Slot,stand);StandOff(r,bot,now);
        Logger.LogInformation("flag stash released slot={Slot} t={Age:F2}",bot.Slot,age);
    }
    // True only while generic recovery must be suppressed.
    private bool ManageReserve(CC4? c4,CCSPlayerController[] players,Navigation? nav,CCSGameRules rules,float now) {
        if(reserve is not {} r)return false;
        if(nav==null || c4==null || c4.EntityHandle.Raw!=r.Item || rules.BombPlanted ||
           c4.StartedArming || betweenRounds) {
            reserve=null;if(nav!=null && r.Stored==0)ResumeRear(r,nav);return false;
        }
        bool same=plans.GetValueOrDefault((byte)2)==r.Setup && r.Setup.Phase==0 && !pending.ContainsKey(2);
        var p=ResolveMember(r.Keeper);
        if(c4.OwnerEntity.IsValid) {
            if(r.Stored==0 && same && p!=null && Present(p) && c4.OwnerEntity.Raw==p.PlayerPawn.Raw && !r.Collect) {
                TryPutDown(r,p,c4,nav,rules,players,now);
                return reserve!=null;
            }
            var holder=players.FirstOrDefault(b=>b.TeamNum==2 && b.PlayerPawn.Raw==c4.OwnerEntity.Raw);
            if(holder==null && r.Collect)return false;
            reserve=null;
            if(!r.Collect && r.Stored==0)ResumeRear(r,nav);
            if(r.Sent>0 && holder!=null) {
                if(r.Collect)recovering=true;
                ReturnToPlay(r,holder,nav);
            }
            return false;
        }
        if(r.Sent<=0 || c4.AbsOrigin==null){reserve=null;return false;}
        var pos=Point.At(c4.AbsOrigin);
        if(r.Collect)return false;
        if(r.Stored==0) {
            if(now-r.Sent<.55f)return true;
            if(DustExit(pos) || !HomeFloor(pos) || Walk(pos,r.Origin)>320) {
                reserve=null;ResumeRear(r,nav);return false;
            }
            r.Floor=pos;r.Stored=now;
            recovering=false;lastCarrier=0;
            Track(2,"队内协同","后场存包","先控图，确认落点再取包",1);
            TeamPrompt(2,"后场存包","全队控图，确认方向后再取包",3);
            Logger.LogInformation("flag stash stored slot={Slot} at={At}",r.Keeper.Slot,pos);
            if(same)JoinDefault(r,nav);
        }
        // The item belongs to the plan after a safe drop, not to the original
        // carrier. He may fight, change jobs or die without pulling the team back.
        float left=rules.RoundStartTime+rules.RoundTime-now;
        string? reason=!same?"战术切换":left<43?"留出转点时间":
            players.Count(t=>t.TeamNum==2 && Present(t))<3?"只剩少数队员":
            Walk(pos,r.Floor)>84?"包的位置变化":ReserveRisk(pos,now)?"后场受压":null;
        if(reason!=null) {
            CallForItem(r,same?0:ActiveTargetSiteForTeam(2),reason,players,nav,pos);
            return false;
        }
        GiveReserveSpace(players,pos,now);
        return true;
    }
    private void CallForItem(Reserve r,int area,string why,CCSPlayerController[] team,Navigation nav,Point at) {
        if(r.Collect && r.Site==area && droppedC4FetcherSlot>=0)return;
        r.Collect=true;r.Site=area;
        if(footwork.TryGetValue(r.Keeper.Slot,out var move) && move.Stowing && move.Who.Pawn==r.Keeper.Pawn)StopStep(r.Keeper.Slot);
        if(droppedC4FetcherSlot>=0)Withdraw(droppedC4FetcherSlot,"reassign item");
        if(!DirectedHold(2) && !team.Any(p=>p.TeamNum==2 && !p.IsBot && RecoveryCost(Position(p),at)<=230))
            SendCollector(team,at,nav);
        string label=area==2?"取包合 B":area==1?"取包合 A":"收回后场包";
        string name=droppedC4FetcherSlot>=0?ReportName(Utilities.GetPlayerFromSlot(droppedC4FetcherSlot)):"就近接应";
        if(!DirectedHold(2)){
            Track(2,"队内协同",label,why+"，"+name,1);
            TeamPrompt(2,label,name+" · "+why,4);
        }
        Logger.LogInformation("flag fetch call slot={Slot} site={Site} reason={Why}",droppedC4FetcherSlot,area,why);
    }
    private void FetchOnExecute(bool toB) {
        if(reserve is not {Sent:>0} r || Nav() is not {} nav)return;
        var c=Utilities.FindAllEntitiesByDesignerName<CC4>("weapon_c4").FirstOrDefault(c=>c.IsValid && c.EntityHandle.Raw==r.Item);
        if(c is {AbsOrigin:{} pt} && !c.OwnerEntity.IsValid)
            CallForItem(r,toB?2:1,"执行已确认",LivePlayers().ToArray(),nav,Point.At(pt));
    }
    private static float CollectionCost(float distance,Duty? job,bool atSite) =>
        distance+(atSite?850:0)+(job switch {Duty.Lead or Duty.Decoy=>1450,Duty.Second=>600,
            Duty.Link=>-125,Duty.Wide=>140,_=>0});
    private CCSPlayerController? PickCollector(CCSPlayerController[] team,Point point,Reserve? staged) {
        float Score(CCSPlayerController p) {
            float distance=RecoveryCost(Position(p),point);
            if(staged==null)return distance;
            var role=staged.Setup.Roles.GetValueOrDefault(p.Slot);
            return CollectionCost(distance,role?.Pawn==p.PlayerPawn.Raw?role.Job:null,p.PlayerPawn.Value!.InBombZone);
        }
        bool Eligible(CCSPlayerController t) => t.TeamNum==2 && IsAvailableBot(t) && Present(t) &&
            AllowsObjective(t.Slot) && !Climbing(t.Slot) && !Fighting(t) && !HoldingGrenade(t) &&
            !t.PlayerPawn.Value!.IsDefusing && !Busy(t.Slot) && t.PlayerPawn.Value!.BlindUntilTime<=Server.CurrentTime;
        var available=team.Where(Eligible).OrderBy(Score).ThenBy(p=>p.Slot).ToArray();
        if(staged is {Collect:true} r && available.Length>1 && r.SkipUntil>Server.CurrentTime)
            return available.First(t=>t.Slot!=r.LastRunner);
        return available.FirstOrDefault();
    }
    private void SendCollector(CCSPlayerController[] team,Point point,Navigation nav) {
        var r=reserve;
        var take=PickCollector(team,point,r is {Collect:true}?r:null);
        if(take==null)return;
        Withdraw(take.Slot,"fetch");
        if(plans.TryGetValue(2,out var plan) && (plan.Phase==0 || r?.Setup!=plan))plan.Roles.Remove(take.Slot);
        nav.Point(take.Slot,point);
        if(nav.IsControlled(take.Slot)) {
            droppedC4FetcherSlot=take.Slot;
            if(r is {Collect:true}) {
                r.Collector=MemberOf(take);
                string Profile(CCSPlayerController p) {
                    var role=r.Setup.Roles.GetValueOrDefault(p.Slot);
                    string status=p.Slot==take.Slot?"pick":!IsAvailableBot(p)||!Present(p)?"player":
                        !AllowsObjective(p.Slot)||Climbing(p.Slot)||Busy(p.Slot)?"busy":
                        Fighting(p)?"contact":HoldingGrenade(p)?"utility":
                        p.PlayerPawn.Value!.BlindUntilTime>Server.CurrentTime?"blind":
                        p.Slot==r.LastRunner && r.SkipUntil>Server.CurrentTime?"retry":"free";
                    return $"{p.Slot}/{role?.Job.ToString()??"route"}/{Walk(Position(p),point):F0}/{status}";
                }
                Logger.LogInformation("flag options {Players}",string.Join(" ",team.Where(p=>p.TeamNum==2 && p.PawnIsAlive &&
                    p.PlayerPawn.Value?.AbsOrigin!=null).Select(Profile)));
                Logger.LogInformation("flag runner slot={Slot} original={Dropper} gap={Gap:F0}",take.Slot,r.Keeper.Slot,Walk(Position(take),point));
            }
        }
    }
    // Native pathing may try to undo a default by sending a waiting player
    // back for the item. Restore only a confirmed backwards drift, and only
    // while that same plan is still staging. Never override contact or the human.
    private bool DriftedToItem(Plan p,CCSPlayerController bot,Role role,Navigation nav,float now) {
        if(!HoldingReserve(p) || reserve==null || role.OnHill || !role.Waiting || role.Rally is not {} rally ||
            role.WaitAt+.6f>now || role.NextCheck>now || role.Job==Duty.Carry || !Present(bot) ||
            Fighting(bot) || HoldingGrenade(bot) || bot.PlayerPawn.Value!.BlindUntilTime>now)return false;
        var here=Position(bot);
        if(Walk(here,rally)<230 || Walk(here,reserve.Floor)+158>=Walk(rally,reserve.Floor))return false;
        role.Waiting=false;role.NextCheck=now+.45f;
        Approach(p,nav,bot.Slot,role,rally);
        return true;
    }
    private bool RejoinExecute(CCSPlayerController p,int site,Navigation nav) {
        if(site is not (1 or 2) || !IsAvailableBot(p) || !Present(p) || !AllowsObjective(p.Slot) ||
           p.TeamNum!=2 || Fighting(p) || HoldingGrenade(p) || p.PlayerPawn.Value!.InBombZone || Busy(p.Slot))return false;
        var (a,b)=Sites();
        int dest=site==2?b:a;
        bool ai=!playerDirectedSides.Contains(2);
        if(dest>=0 && MoveBotToSiteSafely(p,nav,dest,site==2,ai) && nav.IsControlled(p.Slot)){
            if(!safeRotates.ContainsKey(p.Slot))assigned[p.Slot]=(2,p.PlayerPawn.Raw,site);
            if(ai)aiControlledSlots.Add(p.Slot);
            return true;
        }
        return false;
    }
    private void ReturnToPlay(Reserve r,CCSPlayerController p,Navigation nav) {
        Logger.LogInformation("flag fetch picked slot={Slot} site={Site} called={Called} elapsed={Age:F1}",p.Slot,r.Site,r.Collect,Server.CurrentTime-r.Sent);
        int site=ActiveTargetSiteForTeam(2);
        if(r.Collect && droppedC4FetcherSlot>=0 && droppedC4FetcherSlot!=p.Slot) {
            var old=Utilities.GetPlayerFromSlot(droppedC4FetcherSlot);
            int previous=droppedC4FetcherSlot;
            droppedC4FetcherSlot=-1;
            if(old is {IsValid:true} && old.TeamNum==2 && IsAvailableBot(old) && Present(old) &&
               r.Collector is {} ticket && ResolveMember(ticket)!=null) {
                nav.Release(previous);
                if(site==r.Site && !DirectedHold(2))RejoinExecute(old,site,nav);
            }
        }
        if(!IsAvailableBot(p) || !Present(p) || !AllowsObjective(p.Slot) || Fighting(p) ||
           p.PlayerPawn.Value!.InBombZone || DirectedHold(2))return;
        if(plans.TryGetValue(2,out var plan) && plan.Phase==0 && IsAttackPlan(plan.Play)){
            if(r.Keeper.Slot!=p.Slot && plan.Roles.TryGetValue(r.Keeper.Slot,out var original) && original.Pawn==r.Keeper.Pawn)
                original.Job=Duty.Link;
            Withdraw(p.Slot,"carry rear");
            int lane=plan.FinalB?3:1;
            var role=new Role{Job=Duty.Carry,Pawn=p.PlayerPawn.Raw,Area=plan.FinalB?2:1,B=plan.FinalB,Lane=lane,Start=Position(p)};
            plan.Roles[p.Slot]=role;
            if(Layout() is {} layout)Approach(plan,nav,p.Slot,role,layout.Deep[lane-1]);
            else SendSite(plan,nav,p.Slot,role,plan.FinalB);
            if(plan.Caller==0 && nav.IsControlled(p.Slot))aiControlledSlots.Add(p.Slot);
            ReportRoles(plan);
        } else if(r.Collect && site is 1 or 2 && site==r.Site) {
            Withdraw(p.Slot,"carry after pickup");
            RejoinExecute(p,site,nav);
            var rows=Book(2);string who=ReportName(p);
            rows.Roles=rows.Roles.Where(name=>!name.Contains(" · 取包合",StringComparison.Ordinal) &&
                !name.StartsWith(who+" · ",StringComparison.Ordinal)).Append(who+" · "+(site==2?"B":"A")+"带包").ToArray();
            reportDirty=true;
        }
    }
}
