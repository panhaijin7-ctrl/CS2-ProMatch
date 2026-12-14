using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private sealed class SaveMove {
        public required byte Team;
        public required uint Pawn;
        public required string Reason;
        public required Point Goal,Origin;
        public Point? Hazard;
        public bool Hold,Manual,Paused;
        public float Issued;
        public int Attempts;
    }
    private sealed record LiveBody(CCSPlayerController Player,CCSPlayerPawn Body);
    private readonly Dictionary<int,SaveMove> autoSaves=new();
    private readonly HashSet<byte> saveManualTeams=new();
    private readonly Dictionary<int,float> saveRetryAfter=new();
    private Point[]? saveSpawnT,saveSpawnCT;
    private (Point Origin,float Radius)[]? plantZones;
    private float saveCheckedAt=-10;
    private readonly HashSet<uint> lateGuard=new();

    private void ClearSaves(byte? side=null)
    {
        foreach(var key in autoSaves.Keys.ToArray()) {
            if(side.HasValue && autoSaves[key].Team!=side)continue;
            navigation?.Release(key);
            autoSaves.Remove(key);
        }
        if(!side.HasValue){lateGuard.Clear();saveManualTeams.Clear();saveRetryAfter.Clear();saveCheckedAt=-10;}
    }
    private void ManualPriority(byte team)
    {
        saveManualTeams.Add(team);
        ClearSaves(team);
    }
    private static int RiflePrice(CCSPlayerPawn pawn)
    {
        foreach(var h in pawn.WeaponServices!.MyWeapons){
            var w=h.Value;
            if(w is not {IsValid:true} || w.OwnerEntity.Raw!=pawn.EntityHandle.Raw)continue;
            var spec=w.As<CCSWeaponBase>().VData;
            if(spec?.GearSlot==gear_slot_t.GEAR_SLOT_RIFLE)return spec.Price;
        }
        return 0;
    }
    private static CPlantedC4? LiveBomb()=>Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4")
        .FirstOrDefault(x=>x.IsValid && x.BombTicking && !x.BombDefused && x.AbsOrigin!=null);
    private static LiveBody[] SavePlayers()=>Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller")
        .Where(p=>p.IsValid && !p.IsHLTV && p.TeamNum is 2 or 3 && p.Pawn.Value is {IsValid:true,Health:>0,LifeState:0,AbsOrigin:not null})
        .Select(p=>new LiveBody(p,p.Pawn.Value!.As<CCSPlayerPawn>()))
        .Where(x=>x.Body.Controller.Raw==x.Player.EntityHandle.Raw).ToArray();
    private static float Flat(Point a,Point b)=>MathF.Sqrt(a.Distance2(b));
    private Point? ChooseRefuge(byte team,Point now,Point? hazard)
    {
        saveSpawnT??=Spawns(2);saveSpawnCT??=Spawns(3);
        return Refuge(now,hazard,team==2?saveSpawnT:saveSpawnCT,team==2?saveSpawnCT:saveSpawnT);
    }
    private bool CanStillPlant(LiveBody[] terrorists,float remaining)
    {
        var c4=Utilities.FindAllEntitiesByDesignerName<CC4>("weapon_c4").FirstOrDefault(k=>k.IsValid && (k.OwnerEntity.IsValid || k.AbsOrigin!=null));
        if(c4==null || c4.StartedArming)return true; // Missing objective data must not concede a round.
        var holder=terrorists.FirstOrDefault(t=>t.Body.EntityHandle.Raw==c4.OwnerEntity.Raw);
        if(holder==null && c4.OwnerEntity.IsValid)return true;
        if(remaining<2.9f)return false;
        if(holder?.Body.InBombZone==true)return true;
        Point bomb=holder==null?Point.At(c4.AbsOrigin!):Point.At(holder.Body.AbsOrigin!);
        plantZones??=Utilities.FindAllEntitiesByDesignerName<CBombTarget>("func_bomb_target")
            .Where(z=>z.IsValid && z.AbsOrigin!=null && z.Collision!=null)
            .Select(z=>{
                var col=z.Collision!;
                // A circle encloses even a rotated trigger. This deliberately shortens travel.
                float x=Math.Max(Math.Abs(col.Mins.X),Math.Abs(col.Maxs.X));
                float y=Math.Max(Math.Abs(col.Mins.Y),Math.Abs(col.Maxs.Y));
                return (Point.At(z.AbsOrigin!),MathF.Sqrt(x*x+y*y)+80);
            }).ToArray();
        if(plantZones.Length==0 || terrorists.Length==0)return true;
        float toBomb=holder!=null?0:Math.Max(0,terrorists.Min(p=>Flat(Point.At(p.Body.AbsOrigin!),bomb))-85);
        float toSite=plantZones.Min(z=>Math.Max(0,Flat(bomb,z.Origin)-z.Radius));
        return 2.9f+(toBomb+toSite)/OptimisticRunSpeed<=remaining+.2f;
    }
    private bool EconomyContinues(CCSGameRules rules,byte side)
    {
        var enemy=Utilities.FindAllEntitiesByDesignerName<CCSTeam>("cs_team_manager")
            .FirstOrDefault(t=>t.IsValid && t.TeamNum==5-side);
        return NextBuyMatters(rules.TotalRoundsPlayed,ConVar<int>.Find("mp_maxrounds")?.Value??24,
            ConVar<int>.Find("mp_overtime_maxrounds")?.Value??6,enemy?.Score??-1,ConVar<bool>.Find("mp_halftime")?.Value??true);
    }
    private void UpdateSaves()
    {
        if(!betweenRounds && autoSaves.Count==0 && (Server.CurrentTime-saveCheckedAt<.45f && Server.CurrentTime>=saveCheckedAt))return;
        saveCheckedAt=Server.CurrentTime;
        if(autoSaves.Count!=0)MaintainSaves();
        var rules=Rules();
        if(rules is not {WarmupPeriod:false,FreezePeriod:false} || (betweenRounds && !rules.BombPlanted) || BotsStopped())return;
        if(ConVar<int>.Find("game_type")?.Value!=0 || ConVar<int>.Find("game_mode")?.Value!=1)return;
        var bomb=rules.BombPlanted?LiveBomb():null;
        if(rules.BombPlanted && bomb==null)return;
        float time=bomb!=null?bomb.C4Blow-Server.CurrentTime:rules.RoundStartTime+rules.RoundTime-Server.CurrentTime;
        if(time<=0 || time>20)return;
        var all=SavePlayers();
        var t=all.Where(x=>x.Player.TeamNum==2).ToArray();
        var ct=all.Where(x=>x.Player.TeamNum==3).ToArray();
        if(bomb==null && (t.Length==0 || ct.Length==0) || betweenRounds && ct.Length!=0)return;
        Point? hazard=bomb==null?null:Point.At(bomb.AbsOrigin!);
        bool arming=bomb==null && Arming();
        bool canPlant=bomb==null && CanStillPlant(t,time);
        foreach(byte side in new byte[]{3,2}){
            bool humanPlanActive = plans.TryGetValue(side, out var activePlan) && activePlan.Caller != 0;
            if(saveManualTeams.Contains(side) || pending.ContainsKey(side) || humanPlanActive || side==3 && bomb==null)continue;
            var friends=side==2?t:ct;
            if(friends.Length==0)continue;
            var sorted=side==2 && hazard.HasValue?friends.OrderBy(x=>Flat(Point.At(x.Body.AbsOrigin!),hazard.Value)).ToArray():Array.Empty<LiveBody>();
            bool guardNear=sorted.Length>0 && Distance3(Point.At(sorted[0].Body.AbsOrigin!),hazard!.Value)<550*550;
            int guards=ct.Length>=2 && t.Length>=3?2:1;
            // Do not swap the designated guard on every crossing or slight
            // change of distance. Only a casualty or loss of coverage reopens it.
            if(sorted.Length>0 && time<=7) {
                var eligible=sorted.Where(x=>Distance3(Position(x.Player),hazard!.Value)<750*750).ToArray();
                lateGuard.RemoveWhere(id=>!eligible.Any(x=>x.Body.EntityHandle.Raw==id));
                foreach(var ally in eligible.OrderBy(x=>Saving(x.Player.Slot))) {
                    if(lateGuard.Count>=guards)break;
                    lateGuard.Add(ally.Body.EntityHandle.Raw);
                }
                guardNear=lateGuard.Count>0 && sorted.Any(x=>lateGuard.Contains(x.Body.EntityHandle.Raw) &&
                    Distance3(Position(x.Player),hazard!.Value)<650*650);
            }
            float best=side==3?friends.Min(x=>DefuseTime(Flat(Point.At(x.Body.AbsOrigin!),hazard!.Value),
                x.Body.ItemServices?.As<CCSPlayer_ItemServices>().HasDefuser==true)):float.MaxValue;
            bool defusing=side==3 && bomb!.BeingDefused && bomb.DefuseCountDown>0 && bomb.DefuseCountDown<=bomb.C4Blow+.05f;
            var started=new List<(string Name,string Reason)>();
            var window=new SaveWindow(time,friends.Length,side==3?t.Length:ct.Length,EconomyContinues(rules,side),best,defusing,canPlant,arming);
            foreach(var body in friends){
                var p=body.Player;
                if(!IsAvailableBot(p) || body.Body.WeaponServices==null || body.Body.IsDefusing || p.HasBeenControlledByPlayerThisRound)continue;
                if(autoSaves.TryGetValue(p.Slot,out var existingSave) && existingSave.Reason=="ai-igl" &&
                    bomb==null && friends.Length+2<=window.Enemies && !arming)continue;
                bool guard=sorted.Length>0 && lateGuard.Contains(body.Body.EntityHandle.Raw);
                var state=new SaverState(side,RiflePrice(body.Body),p.InGameMoneyServices?.Account??0,
                    hazard is {} h?Flat(Position(p),h):0,guard,guardNear,Fighting(p));
                string? reason=SaveReason(window,state,bomb!=null);
                if(reason==null) {
                    if(autoSaves.TryGetValue(p.Slot,out var old) && old.Reason=="postplant escape" &&
                        bomb!=null && !guard && lateGuard.Count>0 && ct.Length>0 && friends.Length>1)continue;
                    // A kit picked up or a new viable defuse must return the team's cover immediately.
                    if(autoSaves.TryGetValue(p.Slot,out var previous) && !previous.Manual && !betweenRounds)
                        if(!state.Contact || SaveReason(window,state with{Contact=false},bomb!=null)==null)
                            EndSave(p.Slot,"objective viable");
                    continue;
                }
                if(!autoSaves.ContainsKey(p.Slot) && (!state.Contact || reason=="defuse clock") && Server.CurrentTime>=saveRetryAfter.GetValueOrDefault(p.Slot))
                    if(BeginSave(p,reason,hazard,false))started.Add((ReportName(p),reason));
            }
            if(started.Count>0 && !betweenRounds) {
                int count=autoSaves.Values.Count(v=>v.Team==side);
                string why=started[0].Reason switch {
                    "defuse clock"=>"拆包时间不足","plant clock"=>"下包时间不足",
                    "blast escape"=>"胜局撤离","postplant escape"=>"已留队友守包",
                    "out of reach"=>"无法及时赶回",_=>"回防时间与人数不利"
                };
                string line=string.Join("、",started.Select(v=>v.Name))+"，"+why;
                if(count==friends.Length)Track(side,"队内协同","撤离保枪",line,count);
                else Note(side,"队内协同","部分队员撤离",line);
            }
        }
    }
    private bool BeginSave(CCSPlayerController p,string reason,Point? hazard,bool manual)
    {
        var nav=Nav();
        if(nav==null || !IsAvailableBot(p) || p.PlayerPawn.Value!.IsDefusing)return false;
        if(Saving(p.Slot) || p.HasBeenControlledByPlayerThisRound ||
            p.TeamNum==2 && CarriesC4(p) && Arming())return false;
        if(!manual && (pending.ContainsKey(p.TeamNum) || playerDirectedSides.Contains(p.TeamNum)))return false;
        var start=Position(p);
        var goal=ChooseRefuge(p.TeamNum,start,hazard);
        if(goal==null){saveRetryAfter[p.Slot]=Server.CurrentTime+1;return false;}
        Withdraw(p.Slot,"save");
        if(plans.TryGetValue(p.TeamNum,out var prior)) prior.Roles.Remove(p.Slot);
        var state=new SaveMove {Team=p.TeamNum,Pawn=p.PlayerPawn.Raw,Reason=reason,Origin=start,Goal=goal.Value,
            Hazard=hazard,Manual=manual,Issued=Server.CurrentTime,Hold=Distance3(start,goal.Value)<125*125};
        if(state.Hold)nav.Hold(p.Slot);else nav.Retreat(p.Slot,goal.Value);
        if(!nav.IsControlled(p.Slot)){saveRetryAfter[p.Slot]=Server.CurrentTime+1;return false;}
        autoSaves[p.Slot]=state;
        Logger.LogInformation("auto save start team={Team} slot={Slot} reason={Reason} hold={Hold} manual={Manual} target={X},{Y},{Z} weaponValue={Price}",
            state.Team,p.Slot,reason,state.Hold,manual,state.Goal.X,state.Goal.Y,state.Goal.Z,RiflePrice(p.PlayerPawn.Value!));
        return true;
    }
    private void EndSave(int slot,string why)
    {
        if(!autoSaves.Remove(slot,out var s))return;
        navigation?.Release(slot);
        Logger.LogInformation("auto save end team={Team} slot={Slot} reason={Reason}",s.Team,slot,why);
    }
    private void MaintainSaves()
    {
        var nav=Nav();if(nav==null){autoSaves.Clear();return;}
        foreach(var (slot,s) in autoSaves.ToArray()){
            var p=Utilities.GetPlayerFromSlot(slot);
            if(p==null || !IsAvailableBot(p) || p.TeamNum!=s.Team || p.PlayerPawn.Raw!=s.Pawn ||
                p.HasBeenControlledByPlayerThisRound || p.PlayerPawn.Value!.IsDefusing){EndSave(slot,"pawn or defuse");continue;}
            if(Fighting(p)){
                // BotNav.Hold pins movement only and keeps stock aim/fire live. A saver must
                // be able to fight from cover without resuming the native pursuit/hunt task.
                if(!s.Paused && !s.Hold){nav.Hold(slot);s.Paused=true;}
                continue;
            }
            Point pos=Position(p);
            if(s.Paused){
                s.Paused=false;s.Origin=pos;s.Issued=Server.CurrentTime;
                if(s.Hold)nav.Hold(slot);else nav.Retreat(slot,s.Goal);
            }
            if(!s.Hold && Distance3(pos,s.Goal)<140*140){
                nav.Hold(slot);s.Hold=true;
                Logger.LogInformation("auto save refuge reached team={Team} slot={Slot}",s.Team,slot);
            }
            if(s.Hold){if(!nav.IsControlled(slot))nav.Hold(slot);continue;}
            bool turnedBack=s.Hazard is {} h && Flat(pos,h)<Flat(s.Origin,h)-130;
            bool stalled=Server.CurrentTime-s.Issued>2.5f && Distance3(pos,s.Origin)<55*55;
            if(turnedBack || stalled || !nav.IsControlled(slot)){
                if(!turnedBack && ++s.Attempts<=1){nav.Retreat(slot,s.Goal);s.Origin=pos;s.Issued=Server.CurrentTime;continue;}
                if(s.Hazard==null || Flat(pos,s.Hazard.Value)>=1175){nav.Hold(slot);s.Hold=true;continue;}
                EndSave(slot,"no safe path");saveRetryAfter[slot]=Server.CurrentTime+8;
            }
        }
    }
    private void RetargetManualSaves()
    {
        if(!autoSaves.Values.Any(s=>s.Manual && s.Hazard==null) || LiveBomb()?.AbsOrigin is not {} bomb)return;
        foreach(var (slot,s) in autoSaves.Where(i=>i.Value.Manual && i.Value.Hazard==null).ToArray()){
            var p=Utilities.GetPlayerFromSlot(slot);
            if(p==null || !IsAvailableBot(p) || p.PlayerPawn.Raw!=s.Pawn)continue;
            EndSave(slot,"bomb planted");BeginSave(p,"call",Point.At(bomb),true);
        }
    }
    private void StartManualSave(CCSPlayerController caller,Navigation nav)
    {
        var team=Teammates(caller);if(team.Length==0){NoTeammates(caller,Order.Save);return;}
        AcceptManual(caller.TeamNum,Order.Save);
        plans.Remove(caller.TeamNum);ReleaseSide(caller.TeamNum);
        var bomb=LiveBomb();Point? hazard=bomb==null?null:Point.At(bomb.AbsOrigin!);
        int saved=team.Count(p=>BeginSave(p,"call",hazard,true));
        if(saved==0){NoRoute(caller,Order.Save,team.Length);return;}
        TrackManual(caller.TeamNum,Order.Save,saved);
        caller.PrintToChat($"[指挥] {saved} 名队友保枪，抵达撤离位置后留守。");
    }
}
