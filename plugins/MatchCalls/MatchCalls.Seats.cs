using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // A roster preference is a soft cost. A round duty is exclusive. Allocate
    // all seats together, so a second lurker cannot displace the trading partner.
    private enum Duty { Anchor, Cover, Pivot, Lead, Second, Link, Watch, Wide, Decoy, Carry }
    private sealed record Station(Duty Job,int Area,int Lane,Point? Point,bool Direct=false);
    private sealed record Candidate(int Slot,string Specialty,float Initiative,bool Carrier,bool Scoped,
        bool Anchor,bool Rotate,Point Start,bool HasFlash) {
        public bool CoverOption {get;init;}
    }
    private Candidate Profile(CCSPlayerController p) {
        var api=RosterFor(p.Slot);
        var detail=api?.Detail(p.Slot)??"";
        var held=p.PlayerPawn.Value!.WeaponServices;
        bool Has(string tool)=>held?.MyWeapons.Any(w=>w.Value is {IsValid:true} item &&
            item.DesignerName==tool && item.OwnerEntity.Raw==p.PlayerPawn.Raw)==true;
        return new(p.Slot,ProRole(p.Slot)??"rifle",api?.EntryInitiative?.Invoke(p.Slot)??.5f,
            CarriesC4(p),Has("weapon_awp"),detail.Contains('锚')||detail.Contains("守点")||
            detail.Contains("anchor",StringComparison.OrdinalIgnoreCase),detail.Contains("轮转")||
            detail.Contains("rotat",StringComparison.OrdinalIgnoreCase),Position(p),Has("weapon_flashbang")) {
                CoverOption=p.TeamNum==3 && dustRound>0 && Server.MapName=="de_dust2" &&
                    midRead is MidRead.Funded or MidRead.PossibleCarry or MidRead.Unknown && Has("weapon_hegrenade")
            };
    }

    private static float Cost(Candidate p,Station seat) {
        if(p.Carrier!=(seat.Job==Duty.Carry))return 10000;
        float walk=seat.Point is {} pt?MathF.Sqrt(Distance3(p.Start,pt)):0;
        float bonus=seat.Job switch {
            Duty.Anchor=>(p.Anchor?8:0)+(p.Specialty=="lurk"?3:p.Specialty=="support"?2:0),
            Duty.Pivot=>(p.Rotate?6:0)+(p.Scoped?9:p.Specialty=="awp"?3:0)-(p.Anchor?6:0),
            Duty.Cover=>(p.Rotate?4:0)+(p.HasFlash?2:0)+(p.Specialty=="support"?2:0),
            Duty.Lead=>(p.Specialty=="entry"?5:p.Specialty=="rifle"?2:0)+p.Initiative*14-(p.Scoped?16:p.Specialty=="awp"?6:0),
            Duty.Second=>(p.Specialty is "rifle" or "entry"?7:p.Specialty=="support"?3:0)+p.Initiative*5-(p.Scoped?15:p.Specialty=="awp"?6:0),
            Duty.Watch=>p.Specialty=="lurk"?10:p.Specialty=="awp"?2:0,
            Duty.Decoy=>(p.Specialty=="lurk"?4:0)+(p.HasFlash?3:0)-(p.Scoped?10:0),
            Duty.Wide=>p.Specialty=="lurk"?4:p.Specialty=="rifle"?2:p.Specialty=="awp"?2:0,
            Duty.Link=>(p.Specialty=="support"?4:0)+(p.HasFlash?3:0)+(p.Scoped?3:0),
            _=>0
        };
        return walk*(seat.Job==Duty.Lead?.005f:.0012f)-bonus;
    }
    // Decide who is eligible to lead before comparing travel and support
    // costs. Otherwise a strong entry can win the second seat by so much
    // that the minimum-cost lineup puts a scoped player in front.
    private static int EntryTier(Candidate p) => p.Carrier ? 4 : p.Scoped ? 3 :
        p.Specialty=="awp" ? 2 : p.Specialty=="entry" ? 0 : 1;
    private static int[] Assign(Candidate[] crew,Station[] seats) {
        int n=crew.Length;
        if(n!=seats.Length||n==0)return Array.Empty<int>();
        var cost=new float[n,n];
        int bestEntry=crew.Min(EntryTier);
        // Integrate a purchased item into the opening assignment instead of
        // sending an A player on a detour. Only the nearest suitable teammate
        // receives this preference; leave all the other role weights unchanged.
        int crosses=seats.Count(s=>s.Area==2);
        int selected=crosses>0?Array.FindIndex(crew,c=>c.CoverOption && !c.Scoped):-1;
        for(int i=0;selected>=0 && i<n;i++) {
            if(!crew[i].CoverOption || crew[i].Scoped)continue;
            Point mark=new(-170,2129,-124);
            if(Distance3(crew[i].Start,mark)<Distance3(crew[selected].Start,mark))selected=i;
        }
        for(int i=0;i<n;i++)for(int j=0;j<n;j++) {
            if(seats[j].Job==Duty.Lead && EntryTier(crew[i])>bestEntry)cost[i,j]=10000;
            else cost[i,j]=Cost(crew[i],seats[j]);
            if(i==selected && (seats[j].Area==3 || crosses>=2 && seats[j].Area==2))
                cost[i,j]-=seats[j].Area==2?6f:4f;
        }
        // At most 120 assignments in a standard match. Bound the search on
        // nonstandard local rosters by filling excess roles greedily.
        var used=new bool[n];var work=new int[n];var best=new int[n];float limit=float.PositiveInfinity;
        var sequence=Enumerable.Range(0,n).OrderBy(j=>seats[j].Job is Duty.Carry or Duty.Lead?0:1).ToArray();
        void Visit(int step,float total) {
            if(step==n){if(total<limit){limit=total;Array.Copy(work,best,n);}return;}
            int j=sequence[step];
            if(n>6){
                int chosen=-1;
                for(int i=0;i<n;i++)if(!used[i] && cost[i,j]<10000 && (chosen<0 || cost[i,j]<cost[chosen,j]))chosen=i;
                if(chosen<0)return;
                work[j]=chosen;used[chosen]=true;Visit(step+1,total+cost[chosen,j]);return;
            }
            for(int i=0;i<n;i++) {
                if(used[i] || cost[i,j]>=10000)continue;
                work[j]=i;used[i]=true;
                Visit(step+1,total+cost[i,j]);
                used[i]=false;
            }
        }
        Visit(0,0);
        return float.IsFinite(limit)?best:Array.Empty<int>();
    }
    private static Station[] DefenseSlots(Order play,int count,Court? map,bool preferB) {
        var jobs=new List<Station>();
        void Site(int area,bool back=false) {
            var shape=area==2?map?.B:map?.A;
            jobs.Add(new(back?Duty.Cover:Duty.Anchor,area,0,back?shape?.Guard:shape?.Center,!back || shape==null));
        }
        void Flex(){
            if(map!=null)jobs.Add(new(Duty.Pivot,3,0,map.Pivot));
            else Site(jobs.Count(j=>j.Area==1)>jobs.Count(j=>j.Area==2)?2:1,true);
        }
        int primary=play switch{Order.StackA or Order.RetakeB=>1,Order.StackB or Order.RetakeA=>2,_=>preferB?2:1};
        if(play==Order.Elastic) {
            Site(primary);Site(3-primary);
            if(count>=4)Flex();
            Site(primary,true);Site(3-primary,true);
        } else if(play is Order.RetakeA or Order.RetakeB){
            Site(primary);Flex();Site(primary,true);
            var weak=primary==1?map?.B.Gates:map?.A.Gates;
            var strong=primary==1?map?.A.Gates:map?.B.Gates;
            jobs.Add(new(Duty.Cover,3-primary,0,weak?[0],weak==null));
            jobs.Add(new(Duty.Cover,primary,0,strong?[1],strong==null));
        } else {
            Site(primary);
            if(count>1)Site(3-primary);
            Site(primary,true);
            if(map!=null)jobs.Add(new(Duty.Cover,primary,0,(primary==1?map.A:map.B).Gates[1]));
            Site(primary);
        }
        while(jobs.Count<count)Site(1+jobs.Count%2);
        return jobs.Take(count).ToArray();
    }
    private static Station[] AttackSlots(Order play,int count,bool carrier,bool b,Routes? map,Court? layout) {
        int main=b?3:1,other=b?1:3;
        Point? at(int lane,bool rear) {
            if(rear && layout!=null)return layout.Rear[lane-1];
            return lane switch {1=>map?.A1,2=>map?.A2,3=>map?.B1,_=>map?.B2};
        }
        var jobs=new List<Station>();
        int free=count-(carrier?1:0);
        void Add(Duty job,int lane,bool rear=false,bool direct=false) {
            if(jobs.Count>=free && job!=Duty.Carry)return;
            jobs.Add(new(job,lane>2?2:1,lane,at(lane,rear),direct||map==null));
        }
        if(IsFake(play) && free>=2)Add(Duty.Decoy,other);
        Add(Duty.Lead,main,false,IsContact(play));
        if(IsRoute(play) && free==2)Add(Duty.Wide,main+1);
        Add(Duty.Second,main,true);
        if(IsFake(play)||IsRoute(play)||IsContact(play)) {
            Add(Duty.Wide,main+1);
            if(IsFake(play))Add(Duty.Link,other,true);
            // The link and the carrier used to share the same rear waypoint.
            // Give the wide player a second instead of stacking bodies on the item.
            else Add(Duty.Link,main+1,true);
        } else {
            // Dust II short and mid share the same narrow first stretch.
            // Leave a companion on the upper route for the returning support.
            Add(Duty.Watch,play==Order.DefaultB && carrier && map==Dust && free>=3?4:other+1);
            Add(Duty.Link,other);
        }
        while(jobs.Count<free) {
            if((IsRoute(play) || IsContact(play)) && jobs.Count==4)
                jobs.Add(new(Duty.Link,b?2:1,main,layout?.Deep[main-1]??at(main,true)));
            else Add(Duty.Link,jobs.Count%2==0?main+1:other,true);
        }
        if(carrier) {
            if(layout!=null && free>0)jobs.Add(new(Duty.Carry,b?2:1,main,layout.Deep[main-1]));
            else Add(Duty.Carry,main,true);
        }
        return jobs.ToArray();
    }
    private static string RoleTitle(Role role) {
        if(role.OnHill)return "山上控中";
        string place=role.Area==1?"A":role.Area==2?"B":Layout()?.PivotName??"机动";
        return role.Job switch {
            Duty.Pivot=>place+"机动",Duty.Anchor=>place+"守点",Duty.Cover=>place+"接应",
            Duty.Lead=>place+"前手",Duty.Second=>place+"跟进",Duty.Decoy=>place+"牵制",
            Duty.Link=>place+"支援",Duty.Watch=>place+"控侧",Duty.Wide=>place+"侧路",
            Duty.Carry=>place+"带包",_=>place
        };
    }
    private void ReportRoles(Plan plan) {
        var rows=plan.Roles.Where(k=>Alive(k.Key,k.Value,plan.Team))
            .Select(k=>ReportName(Utilities.GetPlayerFromSlot(k.Key))+" · "+(ClimbDuty(k.Key)??(Keeping(k.Key)?"放包中":RoleTitle(k.Value)))).ToArray();
        Book(plan.Team).Roles=rows;reportDirty=true;
    }
    private void StartPlan(CCSPlayerController caller,Order play,Navigation nav)=>
        StartAiTeamPlan(caller.TeamNum,caller,play,nav);
    private void StartAiTeamPlan(byte team,CCSPlayerController? humanCaller,Order play,Navigation nav) {
        if(team==3 && humanCaller==null && WatchingDrop)return;
        bool ai=humanCaller==null;
        bool boost=BoostOrder(play);
        var requestedPlay=play;
        if(boost) {
            if(team!=2 || Server.MapName!="de_cache")return;
            play=play==Order.BoostA?Order.DefaultA:Order.DefaultB;
        }
        var bots=(ai?LivePlayers().Where(p=>p.TeamNum==team):Teammates(humanCaller!))
            .Where(p=>IsAvailableBot(p) && Present(p) && !p.PlayerPawn.Value!.IsDefusing &&
                (!Busy(p.Slot) || !ai && Saving(p.Slot))).OrderBy(p=>p.Slot).ToArray();
        if(bots.Length==0){if(!ai)NoTeammates(humanCaller!,play);return;}
        var route=MapRoutes();
        if(IsRoute(play)&&route==null){humanCaller?.PrintToChat("[指挥] 这张图缺少双线路线。");return;}
        var (a,b)=Sites();
        if(a<0||b<0){humanCaller?.PrintToChat("[指挥] 未识别到两个包点。");return;}
        var p=new Plan{Play=play,Team=team,Caller=humanCaller?.EntityHandle.Raw??0,SiteA=a,SiteB=b,
            FinalB=Destination(play)==2 || play==Order.RetakeB,Started=Server.CurrentTime};
        p.Deadline=ComputePlanDeadline(play,p.Started);
        var profiles=bots.Select(Profile).ToArray();
        bool preferB=iglHistory.TakeLast(3).Count(h=>h.PlantSite=="B")>iglHistory.TakeLast(3).Count(h=>h.PlantSite=="A");
        if(iglHistory.Count==0 && team==3 && defenseA is {} ca && defenseB is {} cb)
            preferB=profiles.Min(v=>Distance3(v.Start,cb))>profiles.Min(v=>Distance3(v.Start,ca));
        var stations=team==2?AttackSlots(play,bots.Length,profiles.Any(v=>v.Carrier),p.FinalB,route,Layout()):
            DefenseSlots(play,bots.Length,Layout(),preferB);
        var crew=Assign(profiles,stations);
        if(crew.Length!=bots.Length){if(!ai)NoRoute(humanCaller!,play,bots.Length);return;}
        if(ai)NewCall(team,"AI/"+play);else AcceptManual(team,play);
        ReleaseSide(team);
        plans[team]=p;
        for(int j=0;j<crew.Length;j++) {
            var bot=bots[crew[j]];
            var task=stations[j];
            Withdraw(bot.Slot,"new role");
            var role=new Role{Pawn=bot.PlayerPawn.Raw,Start=Position(bot),B=task.Area==2,
                Area=task.Area,Job=task.Job,Lane=task.Lane,
                Lead=task.Job==Duty.Decoy || (IsContact(play)&&task.Job==Duty.Lead)};
            p.Roles[bot.Slot]=role;
            if(!task.Direct && task.Point is {} target)Approach(p,nav,bot.Slot,role,target);
            else SendSite(p,nav,bot.Slot,role,task.Area==2);
            if(!nav.IsControlled(bot.Slot))p.Roles.Remove(bot.Slot);
            else if(ai)aiControlledSlots.Add(bot.Slot);
        }
        if(p.Roles.Count==0){plans.Remove(team);if(!ai)NoRoute(humanCaller!,play,bots.Length);return;}
        PrepareReserve(p,nav);
        bool climbing=BeginClimb(p,nav,boost);
        if(boost && !climbing)humanCaller?.PrintToChat("[指挥] 没有两名合适的双架队友，改走常规默认。");
        PairStaged(p);
        ReportRoles(p);
        var slots=string.Join(",",p.Roles.Select(k=>$"{k.Key}:{k.Value.Job}/{k.Value.Area}/{k.Value.Lane}"));
        Logger.LogInformation("team plan side={Side} play={Play} seats={Seats} human={Human}",team,play,slots,!ai);
        if(ai)RecordAccepted(team,play,true);
        else {
            TrackManual(team,boost && climbing?requestedPlay:play,p.Roles.Count);
            string message=IsDefensePlan(play)?"已分配防区。下包后按剩余时间回防。":
                $"{(IsContact(play)?"等待前点交火":IsFake(play)?"先牵制再合点":"先按各自路线展开")}，最迟 {p.Deadline-p.Started:F0} 秒执行，可提前叫 go。";
            Notice(p,$"{p.Roles.Count} 名队友收到「{Title(boost && climbing?requestedPlay:play)}」。{message}");
        }
        if(IsDefensePlan(play)&&Rules()?.BombPlanted==true)ReactToPlant();
    }
}
