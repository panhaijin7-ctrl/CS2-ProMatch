using System;
using System.Linq;
using System.Collections.Generic;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private sealed class LooseWatch {
        public required Receipt Ticket;
        public required Point Seen;
        public required Point Witness;
        public float SeenAt, CheckAt;
        public int Zone;
        public readonly Dictionary<int,(Member Who, Point Goal, bool Near)> Posts=new();
    }
    private LooseWatch? looseWatch;
    private bool WatchingDrop => looseWatch is {} guard && Current(guard.Ticket);
    private bool OnWatch(int slot) => WatchingDrop && looseWatch!.Posts.ContainsKey(slot);
    private bool SeesLoose(CCSPlayerController p,Point spot) {
        if(!p.IsValid || !p.PawnIsAlive || p.TeamNum!=3 || !Present(p) ||
           p.PlayerPawn.Value is not {IsValid:true,Health:>0,LifeState:0,AbsOrigin:not null,EyeAngles:{} look} body ||
           body.BlindUntilTime>Server.CurrentTime)return false;
        var feet=Position(p);
        if(Distance3(feet,spot)>1610*1610)return false;
        var eye=feet with {Z=feet.Z+Math.Clamp(body.ViewOffset.Z,42f,68f)};
        var top=spot with {Z=spot.Z+5};
        // A drop notification on the server is not itself a CT sighting.
        return VisibleSample(eye,top,look.X,look.Y);
    }
    private static bool CoversLoose(Point feet,Point at) =>
        Math.Abs(feet.Z-at.Z)<105 && Walk(feet,at)<=615 &&
        ClearWorldRay(feet with{Z=feet.Z+54},at with{Z=at.Z+5});
    private static Point PickWatchPost(CCSPlayerController p, LooseWatch g, List<Point> occupied) {
        var here=Position(p);var target=g.Seen;
        bool Distant(Point spot)=>occupied.All(x=>Walk(x,spot)>107);
        if(CoversLoose(here,target) && Walk(here,target)>=72 && Distant(here))return here;
        var map=Layout();
        IEnumerable<Point> options=new[]{g.Witness};
        if(map!=null)options=options.Concat(map.A.Spots).Concat(map.B.Spots).Concat(map.Rear)
            .Concat(map.Deep).Append(map.Pivot).Concat(map.Trails.SelectMany(path=>path));
        // Only take verified map nodes or a real teammate's observed floor position.
        // Do not place a whole team on the item's origin, especially on Nuke.
        var choices=options.Distinct().Where(a=>Math.Abs(a.Z-target.Z)<105 && Walk(a,target) is >=110 and <650 && Distant(a))
            .OrderBy(a=>Walk(here,a)+.6f*Math.Abs(Walk(a,target)-305)).ToArray();
        foreach(var pt in choices)if(CoversLoose(pt,target))return pt;
        if(choices.Length>0)return choices[0];
        if(Walk(here,target)<580 && Math.Abs(here.Z-target.Z)<=110)return here;
        return g.Witness;
    }
    private void EndWatch(string reason,bool announce) {
        if(looseWatch is not {} g)return;
        looseWatch=null;
        foreach(var (id,s) in g.Posts) {
            if(!assigned.TryGetValue(id,out var v) || v.Pawn!=s.Who.Pawn || v.Team!=3)continue;
            if(s.Who.Ticket!=Stamp(3,id))continue;
            navigation?.Release(id);
            assigned.Remove(id);aiControlledSlots.Remove(id);
        }
        if(announce && !betweenRounds && Current(g.Ticket)) {
            Book(3).Roles=Array.Empty<string>();
            Track(3,"队内协同","解除守包",reason,0);
            TeamPrompt(3,"解除守包",reason,3);
        }
        Logger.LogInformation("loose watch end reason={Why}",reason);
    }
    private void BeginWatch(CCSPlayerController witness,Point pt,float now,CCSPlayerController[] team) {
        EndWatch("更新位置",false);
        DisarmOpening(3);plans.Remove(3);vacancies.Remove(3);
        NewCall(3,"visible loose C4");ReleaseSide(3);
        foreach(var p in team)if(IsAvailableBot(p) && Present(p) && !Saving(p.Slot))Withdraw(p.Slot,"守掉包");
        var g=looseWatch=new LooseWatch{Ticket=Stamp(3),Seen=pt,Witness=Position(witness),SeenAt=now,Zone=ZoneAt(pt)};
        string area=g.Zone is 1 or 2 ? AreaName(g.Zone) : "点外";
        var message=area+"掉包，守包";
        TeamPrompt(3,"看见掉包  ·  "+ReportName(witness),message,5);
        RecordTeamObservation(3,message);
        Track(3,"队内协同","守掉包",area+"确认掉包，停止异点补位",team.Count(IsAvailableBot));
        Logger.LogInformation("loose watch start area={Area} witness={Witness} team={Count}",g.Zone,witness.Slot,team.Length);
    }
    private void UpdateWatchPosts(LooseWatch g,CCSPlayerController[] team,Navigation nav,float now) {
        if(now<g.CheckAt)return;
        g.CheckAt=now+.45f;
        foreach(var (id,v) in g.Posts.ToArray())if(ResolveMember(v.Who)==null) {
            if(assigned.TryGetValue(id,out var a) && a.Pawn==v.Who.Pawn && v.Who.Ticket==Stamp(3,id)){
                nav.Release(id);assigned.Remove(id);aiControlledSlots.Remove(id);
            }
            g.Posts.Remove(id);
        }
        var taken=team.Where(p=>!p.IsBot).Select(Position).ToList();
        taken.AddRange(g.Posts.Values.Select(v=>v.Goal));
        bool changed=false;
        foreach(var p in team.Where(IsAvailableBot).OrderBy(p=>Distance3(Position(p),g.Seen))){
            int id=p.Slot;
            if(!Present(p) || Saving(id) || p.PlayerPawn.Value!.IsDefusing)continue;
            if(!g.Posts.TryGetValue(id,out var v)){
                var goal=PickWatchPost(p,g,taken);taken.Add(goal);
                g.Posts[id]=v=(MemberOf(p),goal,false);changed=true;
            }
            if(Fighting(p) || HoldingGrenade(p)){
                if(assigned.Remove(id)){nav.Release(id);aiControlledSlots.Remove(id);}
                continue;
            }
            var pos=Position(p);
            bool reached=Distance3(pos,v.Goal)<93*93 || CoversLoose(pos,g.Seen) && Walk(pos,g.Seen) is >=100 and <=448 &&
                g.Posts.All(k=>k.Key==id || Walk(pos,k.Value.Goal)>96);
            if(nav.IsControlled(id) && assigned.TryGetValue(id,out var a) && a.Pawn==v.Who.Pawn && v.Near==reached)continue;
            if(reached)nav.Hold(id);else nav.Point(id,v.Goal);
            if(!nav.IsControlled(id))continue;
            g.Posts[id]=(v.Who,reached?pos:v.Goal,reached);
            assigned[id]=(3,p.PlayerPawn.Raw,-1);aiControlledSlots.Add(id);
        }
        if(changed) {
            Book(3).Roles=team.Where(p=>g.Posts.ContainsKey(p.Slot)).Select(p=>ReportName(p)+" · 守掉包").ToArray();
            reportDirty=true;
        }
    }
    private void CheckLooseWatch() {
        if(betweenRounds || Rules() is not {WarmupPeriod:false,FreezePeriod:false,BombPlanted:false} ||
           playerDirectedSides.Contains(3) || pending.ContainsKey(3) || DirectedHold(3) || BotsStopped() || Nav() is not {} nav) {
            EndWatch("任务切换",false);return;
        }
        var obj=Utilities.FindAllEntitiesByDesignerName<CC4>("weapon_c4").FirstOrDefault(c=>c.IsValid && !c.OwnerEntity.IsValid && c.AbsOrigin!=null);
        if(obj==null && looseWatch==null)return;
        var defenders=LivePlayers().Where(p=>p.TeamNum==3 && Present(p)).ToArray();
        if(defenders.Length==0){EndWatch("无人留守",false);return;}
        float now=Server.CurrentTime;
        if(looseWatch is {} prev && !Current(prev.Ticket))EndWatch("改令",false);
        if(obj?.AbsOrigin is {} loc) {
            var at=Point.At(loc);
            if(defenders.FirstOrDefault(p=>SeesLoose(p,at)) is {} witness) {
                if(looseWatch==null || Distance3(looseWatch.Seen,at)>196*196 || Math.Abs(looseWatch.Seen.Z-at.Z)>94)
                    BeginWatch(witness,at,now,defenders);
                looseWatch!.SeenAt=now;looseWatch.Seen=at;
            }
        }
        if(looseWatch is not {} watch)return;
        if(watch.SeenAt!=now) {
            // Seeing an empty floor cancels the call. With no eyes on the old
            // position, expire the last sighting instead of tracking an unseen pickup.
            if(defenders.Any(p=>SeesLoose(p,watch.Seen)) &&
               (obj?.AbsOrigin is not {} current || Distance3(watch.Seen,Point.At(current))>56*56)){
                EndWatch("原位置已看不到包",true);return;
            }
            if(now-watch.SeenAt>9f) {EndWatch("掉包位置已失去视野",true);return;}
        }
        UpdateWatchPosts(watch,defenders,nav,now);
    }
}
