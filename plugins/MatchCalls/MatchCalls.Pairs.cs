using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private sealed record Wave(Member Who,int Target,bool ToB,bool Ai,float Due,float Latest)
    {
        public byte Side => Who.Side;
    }
    private sealed record Pair(Member First,Member Second,float Until);
    private readonly Dictionary<byte,Pair> formations=new();
    private readonly Dictionary<int,Wave> waitingWave=new();

    private void SetPair(CCSPlayerController lead,CCSPlayerController second,float until)
    {
        formations[lead.TeamNum]=new(MemberOf(lead),MemberOf(second),until);
        Logger.LogInformation("sync pair team={Team} first={First} second={Second}",lead.TeamNum,lead.Slot,second.Slot);
    }

    private void PairStaged(Plan plan)
    {
        if(plan.Team!=2 || plan.Phase!=0 || plan.Play is not (Order.DefaultA or Order.DefaultB or Order.RouteA or Order.RouteB))return;
        var group=plan.Roles.Where(k=>k.Value.Rally!=null && Alive(k.Key,k.Value,2))
            .GroupBy(k=>k.Value.Lane).Select(g=>g.Select(k=>Utilities.GetPlayerFromSlot(k.Key)!)
                .Where(p=>Present(p) && !CarriesC4(p) && !Busy(p.Slot) && !Paired(p.Slot))
                .OrderBy(p=>plan.Roles[p.Slot].Job switch {Duty.Lead=>0,Duty.Second=>1,_=>2})
                .ThenBy(InitiativeRank).ToArray())
            .Where(g=>g.Length>=2).OrderByDescending(g=>g.Any(b=>plan.Roles[b.Slot].Job==Duty.Lead)).ThenBy(g=>InitiativeRank(g[0])).FirstOrDefault();
        if(group!=null)SetPair(group[0],group[1],Math.Min(plan.Deadline,Server.CurrentTime+19f));
    }

    private bool SpaceAtRally(Plan plan,int slot,Role r,Point at)
    {
        if(plan.Team!=2 || !formations.TryGetValue(2,out var pair) || pair.Second.Slot!=slot ||
            r.Rally is not {} rally || ResolveMember(pair.First) is not {} front ||
            !plan.Roles.TryGetValue(front.Slot,out var first) || first.Lane!=r.Lane || !first.Waiting)return false;
        float gap=Distance3(Position(front),at);
        return gap>=105*105 && gap<=235*235 && Distance3(at,rally)<=310*310 && ClearLane(at,Position(front));
    }

    private void ChooseWavePartners(CCSPlayerController[] bots)
    {
        // Preserve the planned entry pair if both are still nearby. A casualty
        // or a split approach can nominate the next available teammate instead.
        Duty? RoleOf(CCSPlayerController b)=>plans.TryGetValue(2,out var p) &&
            p.Roles.TryGetValue(b.Slot,out var r) && r.Pawn==b.PlayerPawn.Raw ? r.Job : null;
        var eligible=bots.Where(b=>waitingWave.ContainsKey(b.Slot) && !CarriesC4(b) && Present(b))
            .OrderBy(b=>EntryTier(Profile(b))).ThenBy(b=>RoleOf(b)==Duty.Lead?0:1)
            .ThenBy(InitiativeRank).ThenByDescending(Equipped).ToArray();
        if(eligible.Length<2)return;
        var first=eligible[0];
        if(RoleOf(first)==Duty.Lead && waitingWave.TryGetValue(first.Slot,out var wave) &&
            wave.Due>Server.CurrentTime+.65f) {
            waitingWave[first.Slot]=wave with{Due=Server.CurrentTime+.65f,Latest=Server.CurrentTime+2.4f};
        }
        foreach(var lead in eligible) {
            var other=eligible.Where(b=>b.Slot!=lead.Slot && Distance3(Position(b),Position(lead))<510*510)
                .OrderBy(b=>RoleOf(b)==Duty.Second?0:1)
                .ThenBy(b=>InitiativeRank(b)*105+MathF.Sqrt(Distance3(Position(lead),Position(b))))
                .FirstOrDefault(b=>ClearLane(Position(lead),Position(b)));
            if(other==null)continue;
            SetPair(lead,other,Server.CurrentTime+6.5f);
            return;
        }
    }

    private void TickWaves(float now,bool urgent,Navigation nav,CCSGameRules rules)
    {
        CheckPickupPace(now,urgent,rules);
        if(waitingWave.Count==0){if(screen!=null)FinishScreen("no wave",false);return;}
        var pair=formations.GetValueOrDefault((byte)2);
        var lead=pair==null?null:ResolveMember(pair.First);
        var buddy=pair==null?null:ResolveMember(pair.Second);
        CheckScreen(now,urgent,lead,buddy);
        bool paired=lead!=null && buddy!=null && Distance3(Position(lead),Position(buddy))<=550*550;
        foreach(var (slot,w) in waitingWave.OrderBy(k=>k.Key==lead?.Slot?0:1).ToArray()){
            var cur=ResolveMember(w.Who);
            if(cur==null || !Present(cur) || rules.BombPlanted || Busy(slot) || w.Ai && playerDirectedSides.Contains(2) ||
                CarriesC4(cur) && cur.PlayerPawn.Value!.InBombZone) {
                waitingWave.Remove(slot);
                if(Current(w.Who.Ticket) && assigned.Remove(slot))nav.Release(slot);
                aiControlledSlots.Remove(slot);continue;
            }
            if(Fighting(cur)){
                waitingWave.Remove(slot);
                if(assigned.Remove(slot))nav.Release(slot);
                aiControlledSlots.Remove(slot);continue;
            }
            if(!urgent && flashLinks.ContainsKey(slot))continue;
            if(WaitsForCarry(slot))continue;
            if(!urgent && paired && screen!=null && (slot==lead!.Slot || slot==buddy!.Slot || CarriesC4(cur)))continue;
            if(!urgent && slot==followSlot && now<followAt && lead!=null && !Fighting(lead))continue;
            if(!urgent && paired && slot==buddy!.Slot && waitingWave.ContainsKey(lead!.Slot) &&
               flashLinks.ContainsKey(lead.Slot))continue;
            if(!urgent && now<w.Latest) {
                bool replacing=pair!=null && lead==null && buddy?.Slot==slot;
                if(now<w.Due && !replacing)continue;
                if(!Equipped(cur))continue;
                if(paired && slot==lead!.Slot && now<w.Due+Patience(cur) &&
                    (!Equipped(buddy!) || Fighting(buddy!) || flashLinks.ContainsKey(buddy!.Slot)))continue;
                if(paired && slot==buddy!.Slot && waitingWave.ContainsKey(lead!.Slot))continue;
            }
            waitingWave.Remove(slot);
            if(assigned.Remove(slot)) nav.Release(slot);
            aiControlledSlots.Remove(slot);
            if(MoveBotToSiteSafely(cur,nav,w.Target,w.ToB,w.Ai) && nav.IsControlled(slot)){
                if(paired && slot==lead!.Slot && waitingWave.ContainsKey(buddy!.Slot)){
                    followSlot=buddy.Slot;followAt=now+.28f;
                }
                if(!safeRotates.ContainsKey(slot)) assigned[slot]=(2,w.Who.Pawn,w.ToB?2:1);
                if(w.Ai) aiControlledSlots.Add(slot);
            }
        }
    }

    // Support the same lane only. A teammate across a wall or on a different
    // assignment is not a delayed partner. Never turn a human into a nav target.
    private void CoordinatePartners(CCSPlayerController[] players,float now,Navigation nav,CCSGameRules rules)
    {
        byte side=rules.BombPlanted?(byte)3:(byte)2;
        if(DirectedHold(side) || pending.ContainsKey(side) || waitingWave.Count>0) return;
        var candidates=players.Where(p=>p.TeamNum==side && Present(p) && !IsOccupied(p) && !Paired(p.Slot) &&
            !p.PlayerPawn.Value!.InBuyZone && !CarriesC4(p) && (Intent(p)>=0 || TravelRole(p)!=null) &&
            (!p.IsBot || Intent(p)!=0 || !nav.IsControlled(p.Slot))).ToArray();
        if(candidates.Length<2)return;
        bool SameWay(CCSPlayerController lead,CCSPlayerController buddy) {
            if(lead.Slot==buddy.Slot || buddy.IsBot && Fighting(buddy))return false;
            int a=Intent(lead),b=Intent(buddy);
            if(a>0 && b>0 && a!=b)return false;
            if(a<0 && b<0 && TravelRole(lead)?.Lane!=TravelRole(buddy)?.Lane)return false;
            if(a*b<0)return false;
            var first=Position(lead);var rear=Position(buddy);
            float d=Distance3(first,rear);
            if(d<75*75 || d>470*470 || Math.Abs(first.Z-rear.Z)>64)return false;
            if(!Along(lead,new Point(first.X*2-rear.X,first.Y*2-rear.Y,first.Z)))return false;
            if(!Along(buddy,first) && (Pace(buddy)>35 || buddy.IsBot && (a==0 || b!=a) && Equipped(buddy)))return false;
            return ClearLane(first,rear);
        }
        if(formations.TryGetValue(side,out var old) && now<old.Until && ResolveMember(old.First) is {} first &&
            ResolveMember(old.Second) is {} second) {
            // Roles are assigned before leaving spawn, but birth order may put
            // the second player ahead. Let the actual front runner set the pace.
            var ra=TravelRole(first)?.Rally;
            bool common=ra!=null && TravelRole(first)?.Lane==TravelRole(second)?.Lane;
            if(ra!=null && common && Distance3(Position(first),ra.Value)>Distance3(Position(second),ra.Value))
                (first,second)=(second,first);
            var human=candidates.FirstOrDefault(p=>!p.IsBot && SameWay(first,p));
            if(human!=null)second=human;
            bool sameRoute=ra!=null && common && human==null && !first.PlayerPawn.Value!.InBuyZone &&
                Distance3(Position(first),Position(second)) is > 290*290 and < 630*630 &&
                Along(first,ra.Value) && ClearLane(Position(first),Position(second));
            if(CanBorrow(first,nav) && !IsOccupied(second) && !Paired(second.Slot) &&
                now>=syncAfter.GetValueOrDefault(first.Slot) && (sameRoute || SameWay(first,second)))
                WaitForSecond(first,second,now);
            if(human!=null || sameRoute || Distance3(Position(first),Position(second))<600*600)return;
        }
        formations.Remove(side);
        foreach(var lead in candidates.Where(p=>Equipped(p) && Pace(p)>65 && (!p.IsBot ||
            CanBorrow(p,nav) && InitiativeRank(p)<4 && now>=syncAfter.GetValueOrDefault(p.Slot)))
            .OrderBy(p=>p.IsBot?InitiativeRank(p):-1)){
            var other=candidates.Where(p=>p.Slot!=lead.Slot)
                .OrderBy(p=>p.IsBot?1:0).ThenBy(p=>Distance3(Position(p),Position(lead)))
                .FirstOrDefault(p=>SameWay(lead,p));
            if(other==null)continue;
            SetPair(lead,other,now+3.6f);
            if(lead.IsBot) WaitForSecond(lead,other,now);
            return;
        }
    }
    private void WaitForSecond(CCSPlayerController lead,CCSPlayerController buddy,float now)
    {
        if(Equipped(buddy) && Distance3(Position(lead),Position(buddy))<290*290 &&
            (buddy.IsBot || Pace(buddy)>45))return;
        if(!Borrow(lead,Tempo.Regroup,Patience(lead),mate:MemberOf(buddy)))return;
        CountTeamAction(lead.TeamNum,"wait");
        syncAfter[lead.Slot]=now+7;
        Signal(lead,buddy,"我等你跟上。");
        Logger.LogInformation("sync regroup leader={First} partner={Second}",lead.Slot,buddy.Slot);
    }
}
