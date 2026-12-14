using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // Inputs contain only the friendly inventory, starting positions and completed
    // rounds. The same policy is used with a model, without one and on timeout.
    private sealed record OpeningFacts(byte Side,int Count,string Buy,int Primary,int Smoke,int Flash,
        int Fire,bool HasAwp,float Initiative,float SpawnBias,bool Routes,int Round,string Map,
        string Clan,RoundMemory[] History);
    private readonly record struct Option(Order Play,float Score,string Why);
    private static int Destination(Order play)=>play switch {
        Order.A or Order.DefaultA or Order.ContactA or Order.RouteA or Order.FakeB or Order.StackA=>1,
        Order.B or Order.DefaultB or Order.ContactB or Order.RouteB or Order.FakeA or Order.StackB=>2,
        _=>0
    };
    private static int Shape(Order play)=>play switch {
        Order.A or Order.B=>1, Order.DefaultA or Order.DefaultB=>2, Order.RouteA or Order.RouteB=>3,
        Order.FakeA or Order.FakeB=>4, Order.ContactA or Order.ContactB=>5,_=>0
    };
    private static string Budget(int played,int regular,bool halftime,int count,int primary,int smoke,int flash)
    {
        if(played==0 || halftime && regular>1 && played==regular/2)return "手枪";
        if(smoke+flash<=2 && (primary==0 || primary==1 && count>=3))return "节省";
        if(primary<Math.Min(3,count))return "混合";
        return "主武器";
    }
    private OpeningFacts ReadOpening(byte side,CCSPlayerController[] team,CCSGameRules rules)
    {
        var (awp,sm,fl,fi,_)=SummarizeEquipment(team);
        int primary=team.Count(HasPrimary);
        var buy=Budget(rules.TotalRoundsPlayed,ConVar<int>.Find("mp_maxrounds")?.Value??24,
            ConVar<bool>.Find("mp_halftime")?.Value??true,team.Length,primary,sm,fl);
        var routes=MapRoutes();
        var runners=team.Where(p=>!CarriesC4(p) && ProRole(p.Slot)!="awp").ToArray();
        if(runners.Length==0)runners=team;
        float best(Point a,Point b)=>runners.Min(p=>MathF.Sqrt(Math.Min(Distance3(Position(p),a),Distance3(Position(p),b))));
        float edge=routes==null?0:Math.Clamp((best(routes.A1,routes.A2)-best(routes.B1,routes.B2))/700f,-1f,1f);
        string club=team.Select(p=>p.Clan?.Trim()).FirstOrDefault(c=>!string.IsNullOrWhiteSpace(c))??"";
        float pace=runners.Max(p=>RosterFor(p.Slot)?.EntryInitiative?.Invoke(p.Slot)??.5f);
        return new(side,team.Length,buy,primary,sm,fl,fi,awp!="无",pace,edge,routes!=null,
            rules.TotalRoundsPlayed+1,Server.MapName,club,iglHistory.ToArray());
    }
    private static Option[] OpeningChoices(OpeningFacts f)
    {
        var options=new List<Option>(10);
        bool t=f.Side==2, low=f.Buy=="节省", light=f.Smoke<=1, ready=f.Flash>=2 && f.Smoke>=2;
        float initiative=Math.Clamp((f.Initiative-.55f)*3f,-.25f,1);
        var own=f.History.Reverse().Take(4).Select(h=>{
            var s=t?h.OwnPlanT:h.OwnPlanCT;
            bool ok=Enum.TryParse<Order>(s,out var o);
            return (Known:ok,Order:o,Won:h.Winner==(t?"T":"CT"),Plant:h.PlantSite);
        }).ToArray();
        // Stable tie breaking. No global A/B toggle or repeat ban. Reusing a
        // winning idea is cheaper than repeating an unsuccessful opening.
        float Tie(Order play) {
            uint h=2166136261;
            foreach(char c in f.Map+"|"+f.Clan+"|"+f.Round+"|"+(int)play)
                h=unchecked((h^c)*16777619);
            h^=h>>16; h=unchecked(h*0x7feb352du);h^=h>>15;
            return h%1000*.0016f;
        }
        void Add(Order play,float score,string why) {
            int target=Destination(play);
            if(t){
                score+=(target==2?1:-1)*f.SpawnBias*(Shape(play)==1?1.15f:.55f);
                int i=0;
                foreach(var hist in own){
                    float weight=1f/(++i);
                    if(!hist.Known)continue;
                    if(hist.Order==play)score-=weight*(hist.Won?2.1f:4.6f);
                    else if(Shape(hist.Order)==Shape(play))score-=weight*.68f;
                    if(target==Destination(hist.Order))score-=weight*(hist.Won?.4f:1.4f);
                }
            }
            var change=AdjustForHistory(f,play);
            if(change.Adjust<=-10)return;
            if(change.Adjust>0)why=change.Why;
            options.Add(new(play,score+Tie(play)+change.Adjust,why));
        }
        if(t) {
            foreach(bool b in new[]{false,true}) {
                Add(b?Order.DefaultB:Order.DefaultA,low?3.5f:f.HasAwp?8.7f:7.55f,"控图后集合");
                Add(b?Order.ContactB:Order.ContactA,(light?8.2f:6.1f)+initiative,"前点接触后提速");
                if(f.Routes && f.Count>=4 && !low && f.Smoke+f.Flash>=2)
                    Add(b?Order.RouteB:Order.RouteA,(ready?8.65f:6.6f)+initiative*.45f,"两路接应");
                if(f.Count>=4 && f.Routes && f.Smoke>=2 && f.Flash>=1 && !low)
                    Add(b?Order.FakeA:Order.FakeB,ready?7.65f:6.3f,"道具充足，留人牵制");
                Add(b?Order.B:Order.A,(low?9.7f:f.Buy=="手枪"?7.1f:5.4f)+initiative+(f.Flash>0?.45f:0),"利用出生位提速");
            }
        } else {
            bool mixed=f.Buy=="混合", pistol=f.Buy=="手枪";
            Add(Order.Elastic,low?6.7f:mixed?8.25f:9.4f,"两边留人，机动位补防");
            // Read only confirmed plants from this half. One loss never justifies
            // abandoning a site. An economy gamble still keeps a weak-side anchor.
            int a=own.Count(h=>h.Plant=="A"), b=own.Count(h=>h.Plant=="B");
            bool stacked=own.Length>0 && own[0].Known && own[0].Order is Order.StackA or Order.StackB;
            foreach(bool defendB in new[]{false,true}) {
                string site=defendB?"B":"A";
                int hits=defendB?b:a;
                int losses=own.Count(h=>!h.Won && h.Plant==site);
                bool pressure=hits>=2 && hits>(defendB?a:b) && losses>0;
                bool repeated=pressure && losses>=2 && own.Length>=2 &&
                    own.Take(2).All(h=>!h.Won && h.Plant==site);
                if(f.Count>=3 && low && !stacked) {
                    float stack=6.55f+hits*.8f;
                    Add(defendB?Order.StackB:Order.StackA,stack,
                        "节省局集中防守，弱侧留人");
                }
                if(!f.Routes || f.Count<4 || f.Smoke+f.Flash<2 || pistol && !ready)continue;
                if(!pistol && !mixed && !pressure && (!ready || !f.HasAwp))continue;
                var order=defendB?Order.RetakeA:Order.RetakeB;
                float score=(mixed?7.85f:low?5.65f:pistol?7.02f:7.75f)+(pressure?1.45f+.43f*losses:0)+(ready?.72f:0);
                if(own.Length>0 && own[0].Known && own[0].Order==order)score-=own[0].Won?.9f:2.8f;
                // Two fresh losses to the same finish justify an extra defender
                // on the next buy. Do not stack on a single sound or a model guess.
                if(repeated && !low && own[0].Order!=order)score=Math.Max(score,13.3f);
                Add(order,score,pressure?site+"区多次被下包，增派一人，弱侧后置":mixed||pistol?"分配有限装备，弱侧保留回防路线":"有烟闪和主狙，弱侧后置接应");
            }
        }
        return options.OrderByDescending(o=>o.Score).ToArray();
    }
    private const float ProposalTolerance=2.05f;
    private static Option[] Shortlist(Option[] ranked) =>
        ranked.Where(o=>o.Score>=ranked[0].Score-ProposalTolerance).Take(5).ToArray();
    private static Option ChooseOpening(Option[] choices,Order? proposal,out bool matched)
    {
        var best=choices[0];
        foreach(var item in Shortlist(choices)) {
            if(item.Play==proposal){matched=true;return item;}
        }
        matched=false;return best;
    }
    private readonly Dictionary<byte,float> modelRetry=new();
    private readonly Dictionary<byte,int> modelFailures=new();
    private readonly Dictionary<byte,string> openingBuy=new();
    private bool AvailableModel(byte side)=>iglConfig.Enabled && !string.IsNullOrWhiteSpace(iglConfig.Endpoint)
        && Server.CurrentTime>=modelRetry.GetValueOrDefault(side);
    private void PlanOnRelease()
    {
        var rules=Rules();
        if(betweenRounds || rules is not {WarmupPeriod:false,BombPlanted:false} || BotsStopped())return;
        var players=LivePlayers().ToArray();
        var human=FindHumanTeam();
        foreach(byte side in new byte[]{2,3}) {
            if(playerDirectedSides.Contains(side)||pending.ContainsKey(side)||plans.ContainsKey(side)||
                !IglSideAllowed(side,human) || openingOrder.ContainsKey(side))continue;
            var team=players.Where(p=>p.TeamNum==side).ToArray();
            if(!team.Any(IsAvailableBot))continue;
            var f=ReadOpening(side,team,rules);
            var choices=OpeningChoices(f);
            Order? proposal=iglPendingOrder.TryGetValue(side,out var proposed)?proposed:null;
            var plan=ChooseOpening(choices,proposal,out bool useModel);
            var name=PickIglName(team);
            if(iglPendingCallout.TryGetValue(side,out var meta))name=meta.IglName;
            var line=Book(side);
            line.Team=f.Clan;
            line.Inventory=$"主武器 {f.Primary} · 烟 {f.Smoke} · 闪 {f.Flash} · 火 {f.Fire}";
            string because=!iglConfig.Enabled ? "模型已关闭" :
                proposal.HasValue ? (useModel?plan.Why:"按实购、出生位与近期路线调整") :
                line.ModelState=="pending"?"冻结结束前未返回":line.ModelState=="idle"?
                (!AvailableModel(side)?"暂缓重试":"冻结期过短"):line.Description;
            openingBuy[side]=f.Buy;
            ApplyAiIglOrder(side,plan.Play,name,Title(plan.Play),printChat:false);
            if(!openingOrder.TryGetValue(side,out string? actual)){
                Track(side,"原生","未接令","没有可用导航或队员",0);
                continue;
            }
            if(proposal.HasValue) {
                line.ModelState=useModel?"adopted":"adjusted";line.Description=because;
            }
            string origin=useModel?line.Model:"本地战术";
            int n=plans.TryGetValue(side,out var running)?running.Roles.Count:waitingWave.Values.Count(w=>w.Side==side);
            string reason=useModel?plan.Why:because+"，"+plan.Why;
            Track(side,origin,Title(plan.Play),reason,n,true);
            if(iglConfig.ChatCallouts) TeamMessage(side,$"[{(useModel?"AI":"本地")}指挥 · {name}] {Title(plan.Play)}");
            Logger.LogInformation("director round={Round} side={Side} source={Source} request={Requested} accepted={Play} budget={Buy} primary={Count} sm={Smoke} fl={Flash} bots={Bots} ms={Ms}",
                f.Round,side,origin,proposal?.ToString()??"-",actual,f.Buy,f.Primary,f.Smoke,f.Flash,n,line.Latency);
        }
        iglPendingOrder.Clear();iglPendingCallout.Clear();
        PublishReport();
    }
}
