using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // Each side may make one early adjustment. A player's command owns the rest of that round.
    private readonly Dictionary<int,(uint Pawn, Point Origin)> startPositions = new();
    private readonly Dictionary<int,(Point At,float Since)> stalledOpening = new();
    private readonly Dictionary<int,float> lastOpeningPurchase = new();
    private readonly HashSet<byte> openingUsed = new();
    private readonly Dictionary<int,OpeningMove> openingMoves = new();
    private float openingAt = float.PositiveInfinity;
    private Point? defenseA, defenseB;
    private sealed record OpeningMove(uint Pawn, byte Team, Point Goal, Point Start, float Began, string Lane,int Buddy=-1,uint BuddyPawn=0);
    private sealed record Runner(CCSPlayerController Player, Point Start, Point Now)
    {
        public float Run => MathF.Sqrt(Start.Distance2(Now));
        public float Towards(Point target)
        {
            float dx=target.X-Start.X, dy=target.Y-Start.Y;
            float length=MathF.Sqrt(dx*dx+dy*dy);
            return ((Now.X-Start.X)*dx+(Now.Y-Start.Y)*dy)/MathF.Max(1,Run*length);
        }
        public bool NearAndAlong(Runner other)
        {
            float dot=(Now.X-Start.X)*(other.Now.X-other.Start.X)+(Now.Y-Start.Y)*(other.Now.Y-other.Start.Y);
            return Now.Distance2(other.Now)<420*420 && dot>0.80f*Run*other.Run;
        }
    }
    private void ClearOpening(bool keepSites=false)
    {
        // The cached release only deletes BotNav's managed slot entry, even on map teardown.
        if(navigation!=null) foreach(int slot in openingMoves.Keys) navigation.Release(slot);
        openingMoves.Clear();
        openingUsed.Clear();
        entryUsed.Clear();
        teamContact.Clear();
        coverPositions.Clear();
        holdingCoverSlots.Clear();
        peekDecision.Clear();
        startPositions.Clear();
        stalledOpening.Clear();
        lastOpeningPurchase.Clear();
        openingAt=float.PositiveInfinity;
        if(!keepSites) defenseA=defenseB=null;
    }
    private void BeginOpening()
    {
        openingAt=Server.CurrentTime;
        var resource=Utilities.FindAllEntitiesByDesignerName<CCSPlayerResource>("cs_player_manager").FirstOrDefault();
        if(resource is {IsValid:true}){
            defenseA=Point.At(resource.BombsiteCenterA);
            defenseB=Point.At(resource.BombsiteCenterB);
        }
        if(MapRoutes()==null) return;
        foreach(var player in LivePlayers()) startPositions[player.Slot]=(player.PlayerPawn.Raw,Position(player));
    }
    private static IEnumerable<CCSPlayerController> LivePlayers() =>
        Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller").Where(p=>
            p.IsValid && !p.IsHLTV && p.TeamNum is 2 or 3 && p.PawnIsAlive &&
            p.PlayerPawn.Value is {IsValid:true,Health:>0,LifeState:0,AbsOrigin:not null} &&
            p.Pawn.Raw==p.PlayerPawn.Raw && p.PlayerPawn.Value.Controller.Raw==p.EntityHandle.Raw);
    private static Point Position(CCSPlayerController player) => Point.At(player.PlayerPawn.Value!.AbsOrigin!);
    private static bool HasPrimary(CCSPlayerController player) => player.PlayerPawn.Value?.WeaponServices?.MyWeapons.Any(
        h=>h.Value is {IsValid:true} gun && gun.As<CCSWeaponBase>().VData?.GearSlot==gear_slot_t.GEAR_SLOT_RIFLE)==true;
    private void GiveUpOpening(int slot,string reason)
    {
        if(!openingMoves.Remove(slot,out var order)) return;
        navigation?.Release(slot);
        var p=Utilities.GetPlayerFromSlot(slot);
        float distance=p is {IsValid:true} && p.PlayerPawn.Raw==order.Pawn && p.PlayerPawn.Value?.AbsOrigin!=null
            ? MathF.Sqrt(order.Start.Distance2(Position(p))) : -1;
        Logger.LogInformation("opening release team={Team} slot={Slot} lane={Lane} reason={Reason} moved={Distance:F0}",
            order.Team,slot,order.Lane,reason,distance);
    }
    private void DisarmOpening(byte team)
    {
        openingUsed.Add(team);
        entryUsed.Add(team);
        foreach(int slot in openingMoves.Where(p=>p.Value.Team==team).Select(p=>p.Key).ToArray()) GiveUpOpening(slot,"call");
    }
    private void UpdateOpening()
    {
        float elapsed=Server.CurrentTime-openingAt;
        bool choosing=elapsed>=2 && elapsed<=8 && openingUsed.Count<2;
        bool pairing=elapsed>=4 && elapsed<=36 && entryUsed.Count<2;
        if(openingMoves.Count==0 && !choosing && !pairing) return;
        if(betweenRounds || Rules() is not {WarmupPeriod:false,FreezePeriod:false,BombPlanted:false} || Arming() || BotsStopped()) {
            stalledOpening.Clear();
            foreach(int slot in openingMoves.Keys.ToArray()) GiveUpOpening(slot,"objective");
            return;
        }
        var nav=Nav();
        if(nav==null){openingMoves.Clear();return;}
        foreach(var pair in openingMoves.ToArray()){
            var bot=Utilities.GetPlayerFromSlot(pair.Key);
            var move=pair.Value;
            float age=Server.CurrentTime-move.Began;
            string? reason=null;
            if(bot==null || !IsAvailableBot(bot) || bot.TeamNum!=move.Team || bot.PlayerPawn.Raw!=move.Pawn) reason="pawn changed";
            else if(CarriesC4(bot) || bot.PlayerPawn.Value!.IsDefusing || HoldingGrenade(bot)) reason="equipment";
            else if(Fighting(bot)) reason="contact";
            else if(move.Buddy>=0 && (!ReadyEntryWeapon(bot) || !LiveBuddy(move) || PeekComplete(move,bot,age) || age>=3.5f)) reason="pair complete";
            else if(!nav.IsControlled(bot.Slot) || Position(bot).Distance2(move.Goal)<105*105 && Math.Abs(Position(bot).Z-move.Goal.Z)<95) reason="arrived";
            else if(age>=2.75f && Position(bot).Distance2(move.Start)<56*56) reason="blocked";
            else if(age>=11) reason="timeout";
            if(reason!=null) GiveUpOpening(pair.Key,reason);
        }
        if(!choosing && !pairing) return;
        var actors=LivePlayers().Where(p=>startPositions.TryGetValue(p.Slot,out var born) && born.Pawn==p.PlayerPawn.Raw)
            .Select(p=>new Runner(p,startPositions[p.Slot].Origin,Position(p))).ToArray();
        if(pairing) TryEntryPair(actors,nav);
        if(!choosing)return;
        foreach(byte team in new byte[]{2,3}){
            if(openingUsed.Contains(team) || pending.ContainsKey(team) || plans.ContainsKey(team) || team==2 && (playerDirectedT || lurkUsed)) continue;
            var friends=actors.Where(r=>r.Player.TeamNum==team).ToArray();
            if(friends.Length<3) continue;
            var running=friends.Where(r=>r.Run>=105).ToArray();
            var crowd=running.Select(r=>running.Where(r.NearAndAlong).ToArray()).OrderByDescending(a=>a.Length).FirstOrDefault();
            if(crowd is {Length:>=3}){
                if(team==2) SplitAttack(friends,crowd,nav); else CoverDefense(friends,crowd,nav);
            } else RelieveSpawnExit(team,friends,nav,elapsed);
        }
    }
    private void RelieveSpawnExit(byte team,Runner[] friends,Navigation nav,float elapsed)
    {
        // With no movement, a group could be buying or waiting for a flash. Require actual
        // repeated movement intent, little progress, and a leader already outside the buy zone.
        var lead=friends.Where(r=>r.Run>=210 && !r.Player.PlayerPawn.Value!.InBuyZone &&
            (team==3 || CarriesC4(r.Player) || ProRole(r.Player.Slot)=="entry"))
            .OrderByDescending(r=>CarriesC4(r.Player)).ThenByDescending(r=>r.Run).FirstOrDefault();
        var slow=friends.Where(r=>r.Run<105).ToArray();
        var pressing=new List<Runner>();
        foreach(var runner in friends) {
            int slot=runner.Player.Slot;
            if(runner.Run>=105 || !Eligible(runner,nav) ||
                lastOpeningPurchase.TryGetValue(slot,out float buy) && Server.CurrentTime-buy<1.5f ||
                !(runner.Player.PlayerPawn.Value!.Bot?.IsStuck==true ||
                    (runner.Player.Buttons & (PlayerButtons.Forward|PlayerButtons.Back|PlayerButtons.Moveleft|PlayerButtons.Moveright))!=0)) {
                stalledOpening.Remove(slot);continue;
            }
            if(!stalledOpening.TryGetValue(slot,out var sample) || Distance3(sample.At,runner.Now)>24*24)
                stalledOpening[slot]=(runner.Now,Server.CurrentTime);
            else if(Server.CurrentTime-sample.Since>=1.25f) pressing.Add(runner);
        }
        if(elapsed<4.5f || lead==null || pressing.Count<2 || team==2 && !friends.Any(r=>CarriesC4(r.Player))) return;
        var jam=pressing.Where(r=>slow.Count(f=>Distance3(r.Now,f.Now)<100*100)>=3 &&
            pressing.Any(f=>f!=r && Distance3(r.Now,f.Now)<100*100)).ToArray();
        if(jam.Length==0) return;
        if(team==3){CoverDefense(friends,jam,nav,new[]{lead});return;}
        var route=MapRoutes()!;
        var lanes=new[]{route.A1,route.A2,route.B1,route.B2};
        int main=Enumerable.Range(0,lanes.Length).MaxBy(i=>lead.Towards(lanes[i])-MathF.Sqrt(lead.Now.Distance2(lanes[i]))/8500f);
        int side=main^1;
        if(friends.Any(r=>r!=lead && r.Run>=100 && r.Towards(lanes[side])>0.55f &&
            r.Towards(lanes[side])>r.Towards(lanes[main])+0.12f))return;
        var relief=jam.OrderBy(r=>ProRole(r.Player.Slot) switch {"lurk"=>0,"rifle"=>1,"support"=>2,_=>3})
            .ThenBy(r=>Distance3(r.Now,lanes[side])).First();
        SendOpening(relief,lanes[side],$"{(main<2?"A":"B")}{side%2+1}/exit",nav);
    }
    private bool Eligible(Runner r,Navigation nav) => !Reserved(r.Player.Slot) && IsAvailableBot(r.Player) && !CarriesC4(r.Player) &&
        !r.Player.PlayerPawn.Value!.IsDefusing && !HoldingGrenade(r.Player) && !Fighting(r.Player) && !nav.IsControlled(r.Player.Slot);
    private static float Distance3(Point a,Point b) => a.Distance2(b) + (a.Z-b.Z)*(a.Z-b.Z);
    private void SendOpening(Runner runner,Point target,string lane,Navigation nav,int? site=null)
    {
        int slot=runner.Player.Slot;
        if(Distance3(runner.Now,target)<160*160)return;
        if(site.HasValue){if(site.Value<0 || !nav.MoveToSite(slot,site.Value))return;}
        else nav.Point(slot,target);
        if(!nav.IsControlled(slot)) return;
        byte team=runner.Player.TeamNum;
        openingUsed.Add(team);
        openingMoves[slot]=new OpeningMove(runner.Player.PlayerPawn.Raw,team,target,runner.Now,Server.CurrentTime,lane);
        Logger.LogInformation("opening route map={Map} team={Team} slot={Slot} role={Role} lane={Lane} start={X}/{Y} target={TX}/{TY}/{TZ}",
            Server.MapName,team,slot,ProRole(slot),lane,runner.Now.X,runner.Now.Y,target.X,target.Y,target.Z);
    }
    private void SplitAttack(Runner[] friends,Runner[] crowd,Navigation nav)
    {
        var carrier=friends.FirstOrDefault(r=>CarriesC4(r.Player));
        if(carrier==null || carrier.Run<100 || !crowd.Any(r=>r.NearAndAlong(carrier))) return;
        var route=MapRoutes()!;
        var lanes=new[]{route.A1,route.A2,route.B1,route.B2};
        // Infer the main path only from the carrier and other friendly runners.
        float Weight(Point p) => 1.5f*carrier.Towards(p)+crowd.Average(r=>r.Towards(p))-
            MathF.Sqrt(carrier.Now.Distance2(p))/8500f;
        int main=Enumerable.Range(0,4).MaxBy(i=>Weight(lanes[i]));
        int side=main^1;
        bool secondaryAlreadyCovered=friends.Except(crowd).Any(r=>r.Run>=100 && r.Towards(lanes[side])>0.55f &&
            r.Towards(lanes[side])>r.Towards(lanes[main])+0.12f);
        if(secondaryAlreadyCovered) return;
        var eligible=crowd.Where(r=>Eligible(r,nav)).ToArray();
        // On a pistol/eco buy, keep the trading pack together and change at most one route.
        int SideRank(Runner r)=>ProRole(r.Player.Slot) switch {"lurk"=>0,"rifle"=>1,"support"=>2,"awp"=>3,_=>4};
        var alternate=eligible.Where(r=>ProRole(r.Player.Slot)!="entry").OrderBy(SideRank).ThenBy(r=>r.Now.Distance2(lanes[side])).FirstOrDefault();
        if(alternate==null)return;
        SendOpening(alternate,lanes[side],$"{(main<2?"A":"B")}{side%2+1}/support",nav);
        if(!openingUsed.Contains(2) || friends.Count(r=>HasPrimary(r.Player))<2)return;
        // On full-buy rounds with 4+ players, pair a second flanker on the split lane for real 3-2 trades.
        if(friends.Length>=4 && crowd.Length>=4) {
            var secondSide=eligible.Where(r=>r!=alternate && ProRole(r.Player.Slot)!="entry").OrderBy(SideRank).ThenBy(r=>r.Now.Distance2(lanes[side])).FirstOrDefault();
            if(secondSide!=null) SendOpening(secondSide,lanes[side],$"{(main<2?"A":"B")}{side%2+1}/flank",nav);
        }
        var entry=eligible.Where(r=>r!=alternate && ProRole(r.Player.Slot)=="entry").OrderBy(r=>r.Now.Distance2(lanes[main])).FirstOrDefault();
        if(entry!=null) SendOpening(entry,lanes[main],$"{(main<2?"A":"B")}{main%2+1}/entry",nav);
    }
    private void CoverDefense(Runner[] friends,Runner[] crowd,Navigation nav,Runner[]? leaders=null)
    {
        if(defenseA is not {} a || defenseB is not {} b || a==b) return;
        // Some floors share x/y (Nuke). Use our verified defender-side landing near each site
        // so the initial headings identify two distinct approaches on that map.
        if(Server.MapName=="de_nuke"){var r=MapRoutes()!; a=r.A1; b=r.B2;}
        float TowardsA(Runner r)=>r.Towards(a)-r.Towards(b);
        float preference=(leaders??crowd).Average(TowardsA);
        if(Math.Abs(preference)<0.15f) return;
        bool weakB=preference>0;
        var weak=weakB?defenseB.Value:defenseA.Value;
        if(friends.Any(r=>(r.Now.Distance2(weak)<430*430 && Math.Abs(r.Now.Z-weak.Z)<125) ||
            (r.Run>=100 && (weakB?-TowardsA(r):TowardsA(r))>0.15f))) return;
        var eligible=crowd.Where(r=>Eligible(r,nav));
        int Rank(Runner r) {
            string detail=RosterFor(r.Player.Slot)?.Detail(r.Player.Slot)??"";
            if(detail.Contains("防守守点") || detail.Contains("anchor",StringComparison.OrdinalIgnoreCase) || detail.Contains('锚'))return 0;
            return ProRole(r.Player.Slot)=="support"?1:2;
        }
        var anchor=eligible.OrderBy(Rank).ThenBy(r=>Distance3(r.Now,weak)).FirstOrDefault();
        if(anchor==null) return;
        var sites=Sites();
        SendOpening(anchor,weak,weakB?"B/cover":"A/cover",nav,weakB?sites.B:sites.A);
    }
}
