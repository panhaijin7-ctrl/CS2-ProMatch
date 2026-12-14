using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private readonly record struct Point(float X,float Y,float Z)
    {
        public static Point At(Vector v) => new(v.X,v.Y,v.Z);
        public float Distance2(Point p) => (X-p.X)*(X-p.X)+(Y-p.Y)*(Y-p.Y);
    }
    private sealed record Routes(Point A1,Point A2,Point B1,Point B2,string NameA,string NameB);
    private static readonly Routes Dust = new(new(1326,1213,-2),new(410,1920,100),new(-465,1715,-112),new(-2010,1310,32),
        "A 大＋小道夹 A","中门＋B 洞夹 B");
    private static readonly Routes Mirage = new(new(481,-1571,-253),new(150,-2220,-40),new(-1050,90,-160),new(-1600,690,0),
        "A 坡＋宫殿夹 A","B 小＋公寓夹 B");
    // Waypoints are walkable nav polygons from the local map build. Inferno A uses the
    // upper balcony, Anubis middle the upper bridge, and Nuke secret the lower floor.
    private static readonly Routes Inferno = new(new(1422,636,124),new(2019,-190,260),new(206,1717,119),new(1832,1353,164),
        "中路＋公寓阳台夹 A","香蕉道＋拱门绕 CT 夹 B");
    private static readonly Routes Nuke = new(new(369,-1009,-388),new(157,-1224,-412),new(1505,-2144,-636),new(629,-180,-412),
        "小屋＋黄门夹 A","外场下秘密通道＋斜坡夹 B");
    private static readonly Routes Ancient = new(new(-1829,-641,76),new(-551,38,119),new(1308,-722,12),new(105,-562,175),
        "A 厅＋中路夹 A","B 坡＋中路侧门夹 B");
    private static readonly Routes Anubis = new(new(1659,1428,-148),new(125,464,-28),new(-1443,-238,107),new(-659,224,-92),
        "A 大＋中门上层夹 A","遗迹＋水道连接夹 B");
    private static readonly Routes Cache = new(new(701,1428,1704),new(216,2276,1692),new(301,-818,1616),new(47,-294,1616),
        "A 大＋蓝门夹 A","B 厅＋棋盘房夹 B");
    private static Routes? MapRoutes() => Server.MapName switch {
        "de_dust2"=>Dust, "de_mirage"=>Mirage, "de_inferno"=>Inferno, "de_nuke"=>Nuke,
        "de_ancient"=>Ancient, "de_anubis"=>Anubis, "de_cache"=>Cache, _=>null
    };
    private static string Title(Order o) => o switch {
        Order.RouteA => MapRoutes()?.NameA ?? Labels[(int)o], Order.RouteB => MapRoutes()?.NameB ?? Labels[(int)o],
        _ => Labels[(int)o]
    };

    private sealed class Role
    {
        public uint Pawn;
        public bool B, Lead, Waiting;
        public int Area, Lane;
        public Duty Job;
        public bool ArrivalHandled,OnHill;
        public float WaitAt,NextCheck;
        public Point Start;
        public Point? Rally;
    }
    private sealed class Plan
    {
        public Order Play;
        public byte Team;
        public uint Caller;
        public int SiteA,SiteB,Phase;
        public bool FinalB;
        public bool HumanCovered;
        public float AuditAt;
        public readonly float[] GapSince = new float[4];
        public readonly float[] ReturnAfter = new float[4];
        public float TogetherSince,CheckUntil,CrowdSince;
        public bool LeadContact;
        public float Started,Deadline;
        public readonly Dictionary<int,Role> Roles = new();
    }
    private readonly Dictionary<byte,Plan> plans = new();
    private bool HasHumanPlan(byte side) => plans.TryGetValue(side, out var pl) && pl.Caller != 0;
    private static float ComputePlanDeadline(Order play, float started) =>
        started + (IsFake(play) ? 22f : IsContact(play) ? 30f : IsRoute(play) ? 36f : (34f + Random.Shared.Next(0, 9)));
    private static bool IsAttackPlan(Order o) => o is Order.FakeA or Order.FakeB or Order.DefaultA or Order.DefaultB
        or Order.ContactA or Order.ContactB or Order.RouteA or Order.RouteB or Order.BoostA or Order.BoostB;
    private static bool IsDefensePlan(Order o) => o is Order.Elastic or Order.StackA or Order.StackB or Order.RetakeA or Order.RetakeB;
    private static bool IsFake(Order o) => o is Order.FakeA or Order.FakeB;
    private static bool IsContact(Order o) => o is Order.ContactA or Order.ContactB;
    private static bool IsRoute(Order o) => o is Order.RouteA or Order.RouteB;
    private static bool CarriesC4(CCSPlayerController bot) => bot.PlayerPawn.Value?.WeaponServices?.MyWeapons
        .Any(h=>h.Value is {IsValid:true} w && w.DesignerName=="weapon_c4")==true;
    private static CCSPlayerController? Commander(Plan p) => new CHandle<CCSPlayerController>(p.Caller).Value;
    private static bool Alive(int slot,Role role,byte team) {
        var bot=Utilities.GetPlayerFromSlot(slot);
        return bot != null && IsAvailableBot(bot)
            && bot.TeamNum==team && bot.PlayerPawn.Raw==role.Pawn;
    }
    private static void Notice(Plan p,string message)
    {
        var caller=Commander(p);
        if(caller is {IsValid:true} && caller.TeamNum==p.Team) caller.PrintToChat("[指挥] "+message);
        Server.PrintToConsole($"[MatchCalls] team={p.Team} plan={p.Play} stage={p.Phase} {message}");
    }
    private void SendSite(Plan p,Navigation nav,int slot,Role role,bool b)
    {
        if(!Alive(slot,role,p.Team) || Busy(slot)) return;
        role.B=b;role.Area=b?2:1;role.Rally=null;
        role.Waiting=false;
        var bot=Utilities.GetPlayerFromSlot(slot)!;
        if(MoveBotToSiteSafely(bot,nav,b?p.SiteB:p.SiteA,b,p.Caller==0)) {
            if(!safeRotates.ContainsKey(slot)) assigned[slot]=(p.Team,role.Pawn,b?2:1);
        }
    }
    private void Hold(Plan p,Navigation nav,int slot,Role role)
    {
        nav.Hold(slot);
        role.Waiting=true;role.WaitAt=Server.CurrentTime;
        assigned[slot]=(p.Team,role.Pawn,-1);
    }
    private void Approach(Plan p,Navigation nav,int slot,Role role,Point target)
    {
        nav.Point(slot,target);
        role.Rally=target;
        assigned[slot]=(p.Team,role.Pawn,-1);
    }
    private static Point[] Spawns(byte team) => Utilities.FindAllEntitiesByDesignerName<CBaseEntity>(
        team==2?"info_player_terrorist":"info_player_counterterrorist")
        .Where(e=>e.IsValid && e.AbsOrigin!=null).Select(e=>Point.At(e.AbsOrigin!)).ToArray();

    // Earliest start only. Actual movement is decided in TickWaves.
    private float ComputeExecuteWaveDelay(CCSPlayerController bot, bool hasEntryAhead)
    {
        if (!hasEntryAhead) return 0.25f;
        if (CarriesC4(bot)) return 2.45f;
        return ProRole(bot.Slot) switch
        {
            "entry" or "rifle" => 0.85f,
            "support" => 1.65f,
            "awp" or "lurk" => 2.35f,
            _ => 1.15f
        };
    }

    private void DispatchStaggeredTExecute(int[] slots, int targetSiteIdx, bool toB, bool aiOwned)
    {
        if (aiOwned && playerDirectedSides.Contains(2) || betweenRounds || Rules()?.BombPlanted==true) return;
        var liveBots = slots.Select(Utilities.GetPlayerFromSlot)
            .Where(b => b != null && IsAvailableBot(b) && b.TeamNum == 2 && !Busy(b.Slot))
            .Cast<CCSPlayerController>()
            .ToArray();
        if (liveBots.Length == 0) return;
        NewCall(2,toB?"execute/B":"execute/A");
        SetExecute(2,toB);
        FetchOnExecute(toB);
        liveBots=liveBots.Where(b=>!Busy(b.Slot)).ToArray();

        bool hasEntryAhead = liveBots.Any(b => !CarriesC4(b) && ProRole(b.Slot) is not ("awp" or "lurk"));
        foreach (var bot in liveBots)
        {
            int slot = bot.Slot;
            if (Busy(slot)) continue;
            Withdraw(slot,"execute");
            uint pawnRaw = bot.PlayerPawn.Raw;
            // Hold during the short staging delay. Superseding calls revoke it.
            if(Nav() is {} stage && !Fighting(bot) && !HoldingGrenade(bot)) {
                stage.Hold(slot); assigned[slot]=(2,pawnRaw,-1);
                if(aiOwned) aiControlledSlots.Add(slot);
            }
            float delay = ComputeExecuteWaveDelay(bot, hasEntryAhead);
            // If bot is on the opposite side of the map, start safe T-spawn rotation immediately (no extra wait).
            if (defenseA is {} sa && defenseB is {} sb && bot.PlayerPawn.Value?.AbsOrigin != null)
            {
                var pos = Position(bot);
                float dTarget = Distance3(pos, toB ? sb : sa);
                float dWrong = Distance3(pos, toB ? sa : sb);
                if (dWrong < dTarget * 0.72f && dTarget > 1350f * 1350f) delay = 0.05f;
            }
            float due=Server.CurrentTime+delay;
            waitingWave[slot]=new(MemberOf(bot),targetSiteIdx,toB,aiOwned,due,due+1.75f);
        }
        SpaceLobbyQueue(liveBots,toB);
        ChooseWavePartners(liveBots);
        WaitForPickup(liveBots,toB);
        formations.TryGetValue(2,out var pair);
        string TaskFor(CCSPlayerController p)=>CarriesC4(p)?"带包":pair?.First.Slot==p.Slot?"前手":pair?.Second.Slot==p.Slot?"跟进":"支援";
        Book(2).Roles=liveBots.Where(b=>waitingWave.ContainsKey(b.Slot))
            .Select(b=>ReportName(b)+" · "+(toB?"B":"A")+TaskFor(b))
            .Concat(droppedC4FetcherSlot>=0?new[]{ReportName(Utilities.GetPlayerFromSlot(droppedC4FetcherSlot))+" · 取包合"+(toB?"B":"A")}:Array.Empty<string>()).ToArray();
        reportDirty=true;
    }

    private void Commit(Plan p,Navigation nav,string reason)
    {
        p.Phase=1;
        if(p.Team==2)Track(2,p.Caller!=0?"玩家战术":"队内协同",p.FinalB?"执行 B":"执行 A",reason,p.Roles.Count(k=>Alive(k.Key,k.Value,p.Team)));
        bool delayed=IsFake(p.Play)&&p.Roles.Any(k=>k.Value.Lead&&Alive(k.Key,k.Value,p.Team))
            &&p.Roles.Any(k=>!k.Value.Lead&&Alive(k.Key,k.Value,p.Team));
        if (p.Team == 2)
        {
            var commitSlots = p.Roles.Where(k => (!delayed || !k.Value.Lead) && Alive(k.Key, k.Value, 2))
                .Select(k => k.Key).ToArray();
            DispatchStaggeredTExecute(commitSlots, p.FinalB ? p.SiteB : p.SiteA, p.FinalB, p.Caller == 0);
        }
        else
        {
            foreach(var (slot,role) in p.Roles) if(!delayed||!role.Lead) {
                if(Saving(slot) || Utilities.GetPlayerFromSlot(slot)?.PlayerPawn.Value?.IsDefusing==true)continue;
                Withdraw(slot,"retake");
                SendSite(p,nav,slot,role,p.FinalB);
                if(p.Caller==0) aiControlledSlots.Add(slot);
            }
        }
        Notice(p,$"{reason}，{(delayed?"主队":"全队")}梯队爆弹合 {(p.FinalB?"B":"A")}。");
        if(delayed){p.Deadline=Server.CurrentTime+4.5f;return;}
        plans.Remove(p.Team);
    }
    private void AdvanceManually(CCSPlayerController caller)
    {
        var nav=Nav();
        if(!plans.TryGetValue(caller.TeamNum,out var p)||nav==null) {
            caller.PrintToChat(pending.ContainsKey(caller.TeamNum)?"[指挥] 已排好，冻结结束后开始。":"[指挥] 目前没有等待执行的分阶段战术。");return;
        }
        if(p.Play==Order.Save){caller.PrintToChat("[指挥] 当前在保枪，可改叫 A、B 或自由行动。");return;}
        if(IsDefensePlan(p.Play)){
            if(!ReactToPlant()) caller.PrintToChat("[指挥] 尚未下包。要提前集中，可直接叫 A 或 B。");
            return;
        }
        if(p.Caller==0) {
            MarkPlayerDirected(p.Team);
            openingOrder.Remove(p.Team);
            p.Caller=caller.EntityHandle.Raw;
            manualCalls[p.Team]=p.Play;
        }
        if(p.Phase==1) FinishTrailers(p,nav);
        else Commit(p,nav,"收到执行指令");
    }
    private void FinishTrailers(Plan p,Navigation nav)
    {
        p.Phase=2;
        foreach(var (slot,role) in p.Roles) if(role.Lead)SendSite(p,nav,slot,role,p.FinalB);
        Notice(p,"佯攻组结束牵制，向主队会合。");
        plans.Remove(p.Team);
    }
    private void Contact(CCSPlayerController? victim,CCSPlayerController? attacker)
    {
        if(victim is not {IsValid:true} || attacker is not {IsValid:true} || victim.TeamNum==attacker.TeamNum)return;
        if(!plans.TryGetValue(2,out var p)||!IsContact(p.Play)||p.Phase!=0)return;
        int slot=victim.TeamNum==2?victim.Slot:attacker.Slot;
        if(p.Roles.TryGetValue(slot,out var role)&&role.Lead&&Nav() is {} nav) {
            if(p.Caller!=0)Commit(p,nav,"前点已交火");
            else p.LeadContact=true;
        }
    }

    private void UpdatePlans()
    {
        if(plans.Count==0)return;
        var nav=Nav();
        if(nav==null){plans.Clear();return;}
        float now=Server.CurrentTime;
        foreach(var p in plans.Values.ToArray()){
            if(p.Caller!=0 && (Commander(p) is not {IsValid:true} caller||caller.TeamNum!=p.Team)){plans.Remove(p.Team);ReleaseSide(p.Team);continue;}
            var alive=p.Roles.Where(k=>Alive(k.Key,k.Value,p.Team)).ToArray();
            if(alive.Length==0){plans.Remove(p.Team);ReleaseSide(p.Team);continue;}
            if(IsDefensePlan(p.Play)){
                if(!ReactToPlant())UpdateDefense(p,nav,now);
                continue;
            }
            RestoreLead(p,nav,now);
            if(p.Phase==1){if(now>=p.Deadline)FinishTrailers(p,nav);continue;}
            foreach(var (slot,role) in alive){
                var bot=Utilities.GetPlayerFromSlot(slot)!;
                var pawn=bot.PlayerPawn.Value!;
                // Never stall the C4 carrier once they enter a bombsite; release immediately so they plant!
                if(p.Team==2 && CarriesC4(bot) && pawn.InBombZone) {
                    nav.Release(slot);
                    assigned.Remove(slot);
                    aiControlledSlots.Remove(slot);
                    p.Roles.Remove(slot);
                    continue;
                }
                if(Busy(slot) || Paired(slot) || bypasses.ContainsKey(slot))continue;
                if(role.Waiting){
                    if(DriftedToItem(p,bot,role,nav,now))continue;
                    if(Fighting(bot) || HoldingGrenade(bot)) {
                        nav.Release(slot);assigned.Remove(slot);aiControlledSlots.Remove(slot);
                        role.Waiting=false;role.NextCheck=now+.65f;
                    }
                    continue;
                }
                if(now<role.NextCheck || Fighting(bot) || HoldingGrenade(bot))continue;
                var pos=Point.At(pawn.AbsOrigin!);
                bool reached=role.Rally is Point rally && pos.Distance2(rally)<140f*140f && Math.Abs(pos.Z-rally.Z)<95f;
                bool staged=role.Rally==null && (p.Play is Order.DefaultA or Order.DefaultB || (IsFake(p.Play)&&!role.Lead)) &&
                    pos.Distance2(role.Start)>900f*900f;
                if(reached||staged||SpaceAtRally(p,slot,role,pos))Hold(p,nav,slot,role);
            }
            if(p.Play==Order.Save)continue;
            bool contactLost=IsContact(p.Play) && !alive.Any(k=>k.Value.Lead);
            bool allReady=alive.All(k=>k.Value.Waiting || k.Value.Lead);
            if(!allReady)p.TogetherSince=0;
            else if(p.TogetherSince<=0)p.TogetherSince=now;
            float age=now-p.Started;
            bool formed=allReady && now-p.TogetherSince>=1.2f && (IsRoute(p.Play) && age>=10 ||
                p.Caller==0 && p.Play is Order.DefaultA or Order.DefaultB && age>=18);
            bool close=Rules() is {} game && game.RoundStartTime+game.RoundTime-now<22;
            if(ReviewAttack(p,nav,now,p.LeadContact||formed||contactLost,close))continue;
            if(p.LeadContact){Commit(p,nav,"前点已交火");continue;}
            if(!formed && !close && age>=10 && now<p.Deadline && ReadTempo(p,age) is {} read) {
                Commit(p,nav,read);continue;
            }
            if(formed||contactLost||now>=p.Deadline||close)Commit(p,nav,formed?"队友已就位":contactLost?"前手减员":close?"剩余时间有限":"到达约定时间");
        }
    }
}
