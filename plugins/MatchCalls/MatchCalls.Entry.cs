using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private readonly HashSet<byte> entryUsed=new();
    private readonly Dictionary<int,(Point At,float Since)> coverPositions=new();
    private readonly Dictionary<(uint Controller,byte Side),float> peekCredit=new();
    private readonly Dictionary<int,bool> peekDecision=new();

    private bool HoldingPosition(Runner cover)
    {
        var pawn=cover.Player.PlayerPawn.Value!;
        var gun=pawn.WeaponServices?.ActiveWeapon.Value;
        if(pawn.InBuyZone || pawn.IsDefusing || pawn.BlindUntilTime>Server.CurrentTime || gun is not {IsValid:true} ||
            gun.As<CCSWeaponBase>().VData?.GearSlot!=gear_slot_t.GEAR_SLOT_RIFLE){
            coverPositions.Remove(cover.Player.Slot);return false;
        }
        if(!coverPositions.TryGetValue(cover.Player.Slot,out var observed) || Distance3(cover.Now,observed.At)>38*38){
            coverPositions[cover.Player.Slot]=(cover.Now,Server.CurrentTime);return false;
        }
        return Server.CurrentTime-observed.Since>=.6f;
    }

    private bool PeekDue(Runner entry,float initiative,float forwardMargin)
    {
        if(peekDecision.TryGetValue(entry.Player.Slot,out bool decision))return decision;
        var key=(entry.Player.EntityHandle.Raw,entry.Player.TeamNum);
        // Accrue only on a genuine paired setup. A forward arrival relative to the covering
        // teammate matters as well as the player's own frequency of opening duels.
        float advantage=Math.Clamp(forwardMargin/240f,0,1);
        float rate=Math.Clamp((initiative-.50f)*2.15f+.08f*advantage,.10f,.88f);
        float credit=peekCredit.GetValueOrDefault(key,.38f)+rate;
        decision=credit>=1f;
        peekDecision[entry.Player.Slot]=decision;
        peekCredit[key]=decision?credit-1f:credit;
        return decision;
    }

    private bool TryCoveredPeek(Runner entry,Runner[] team,HashSet<int> holding,float initiative,Navigation nav)
    {
        float elapsed=Server.CurrentTime-openingAt;
        if(elapsed<5 || elapsed>22 || defenseA is not {} a || defenseB is not {} b || a==b || entry.Run<120)return false;
        bool siteA=Distance3(entry.Now,a)<Distance3(entry.Now,b);
        var site=siteA?a:b;
        if(Distance3(entry.Now,site)>735*735 || Math.Abs(entry.Now.Z-site.Z)>130)return false;
        var routes=MapRoutes()!;
        var lanes=siteA?new[]{routes.A1,routes.A2}:new[]{routes.B1,routes.B2};
        foreach(var lane in lanes.Where(l=>Math.Abs(l.Z-entry.Now.Z)<=165).OrderBy(l=>Distance3(entry.Now,l))) {
            float entryDistance=MathF.Sqrt(Distance3(entry.Now,lane));
            if(entryDistance<125 || entryDistance>1540)continue;
            foreach(var buddy in team.Where(r=>r!=entry && holding.Contains(r.Player.Slot) && !ReportedContact(r))){
                float gap=entry.Now.Distance2(buddy.Now);
                if(gap<52*52 || gap>320*320 || Math.Abs(entry.Now.Z-buddy.Now.Z)>58 ||
                    Distance3(buddy.Now,site)>640*640 || Math.Abs(buddy.Now.Z-site.Z)>130)continue;
                // Only make the nearer defender take the angle. The partner stays behind.
                float margin=MathF.Sqrt(Distance3(buddy.Now,lane))-entryDistance;
                if(margin<42)continue;
                if(!PeekDue(entry,initiative,margin))return false;
                return AssignEntry(entry,buddy,lane,"entry/peek",nav);
            }
        }
        return false;
    }

    private bool PeekComplete(OpeningMove move,CCSPlayerController bot,float elapsed)
    {
        if(move.Lane!="entry/peek")return false;
        var partner=Utilities.GetPlayerFromSlot(move.Buddy);
        var now=Position(bot);
        return partner==null || !coverPositions.TryGetValue(partner.Slot,out var observed) ||
            Distance3(Position(partner),observed.At)>62*62 || partner.PlayerPawn.Value!.BlindUntilTime>Server.CurrentTime ||
            partner.PlayerPawn.Value.WeaponServices?.ActiveWeapon.Value?.As<CCSWeaponBase>().VData?.GearSlot!=gear_slot_t.GEAR_SLOT_RIFLE ||
            elapsed>=1.65f || Distance3(now,move.Start)>=205*205 ||
            Math.Abs(now.Z-move.Start.Z)>75 || Distance3(now,Position(partner))>395*395;
    }
    private readonly HashSet<int> holdingCoverSlots=new();
    private readonly Dictionary<int,(uint Pawn,float Until)> teamContact=new();

    private void NoteContact(CCSPlayerController player)
    {
        if(player.TeamNum is 2 or 3 && player.PawnIsAlive && player.Pawn.Raw==player.PlayerPawn.Raw)
            teamContact[player.Slot]=(player.PlayerPawn.Raw,Server.CurrentTime+1.25f);
    }

    private static bool ReadyEntryWeapon(CCSPlayerController player)
    {
        var item=player.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value;
        if(player.PlayerPawn.Value!.BlindUntilTime>Server.CurrentTime || item is not {IsValid:true} ||
            item.As<CCSWeaponBase>().VData?.GearSlot!=gear_slot_t.GEAR_SLOT_RIFLE)return false;
        return item.DesignerName is "weapon_ak47" or "weapon_m4a1" or "weapon_m4a1_silencer" or "weapon_famas" or
            "weapon_galilar" or "weapon_aug" or "weapon_sg556" or "weapon_mp9" or "weapon_mac10" or "weapon_mp7" or
            "weapon_mp5sd" or "weapon_ump45" or "weapon_p90" or "weapon_bizon";
    }

    private static bool LiveBuddy(OpeningMove move)
    {
        var friend=Utilities.GetPlayerFromSlot(move.Buddy);
        return friend is {IsValid:true,PawnIsAlive:true} && friend.TeamNum==move.Team &&
            friend.Pawn.Raw==move.BuddyPawn && friend.PlayerPawn.Raw==move.BuddyPawn &&
            friend.PlayerPawn.Value is {Health:>0,LifeState:0,IsDefusing:false} pawn && pawn.Controller.Raw==friend.EntityHandle.Raw;
    }

    private bool ReportedContact(Runner friend)
    {
        var p=friend.Player;
        return p.PlayerPawn.Value!.Bot?.IsEnemyVisible==true ||
            (teamContact.TryGetValue(p.Slot,out var contact) && contact.Pawn==p.PlayerPawn.Raw && Server.CurrentTime<contact.Until);
    }

    private void TryEntryPair(Runner[] actors,Navigation nav)
    {
        foreach(byte side in new byte[]{2,3}) {
            if(entryUsed.Contains(side) || pending.ContainsKey(side) || HasHumanPlan(side) || side==2 && playerDirectedT)continue;
            var team=actors.Where(r=>r.Player.TeamNum==side).ToArray();
            if(team.Length<3 || side==2 && !team.Any(r=>CarriesC4(r.Player)))continue;
            if(side==3){
                holdingCoverSlots.Clear();
                foreach(var defender in team)if(HoldingPosition(defender))holdingCoverSlots.Add(defender.Player.Slot);
            }
            foreach(var entry in team.Where(r=>ProRole(r.Player.Slot)=="entry")) {
                var p=entry.Player;
                var tendency=RosterFor(p.Slot)?.EntryInitiative?.Invoke(p.Slot);
                if(tendency is not >=0.60f || !Eligible(entry,nav) || !ReadyEntryWeapon(p) || p.PlayerPawn.Value!.InBuyZone)continue;
                float reach=200+160*Math.Clamp(tendency.Value,0,1);
                var nearby=team.Where(r=>{
                    float d=r.Now.Distance2(entry.Now);
                    return r!=entry && d>=145*145 && d<=reach*reach && Math.Abs(r.Now.Z-entry.Now.Z)<64 &&
                        !r.Player.PlayerPawn.Value!.InBuyZone && !r.Player.PlayerPawn.Value.IsDefusing;
                }).OrderBy(r=>r.Now.Distance2(entry.Now)).ToArray();
                if(side==3 && TryCoveredPeek(entry,team,holdingCoverSlots,tendency.Value,nav))break;
                // A T entry needs the carrier and a second teammate already committed.
                if(side!=2 || entry.Run<100 || team.Count(r=>HasPrimary(r.Player))<2)continue;
                var carrier=nearby.FirstOrDefault(r=>CarriesC4(r.Player) && r.Run>=165 && entry.NearAndAlong(r));
                if(carrier==null)continue;
                var route=MapRoutes()!;
                var lanes=new[]{route.A1,route.A2,route.B1,route.B2};
                var lane=lanes.MaxBy(t=>carrier.Towards(t)-MathF.Sqrt(carrier.Now.Distance2(t))/8500f);
                if(carrier.Towards(lane)<0.70f || entry.Towards(lane)<0.65f ||
                    MathF.Sqrt(entry.Now.Distance2(lane))-MathF.Sqrt(carrier.Now.Distance2(lane))<80)continue;
                bool backup=team.Any(r=>r!=entry && r!=carrier && r.Run>=95 && carrier.NearAndAlong(r) &&
                    r.Now.Distance2(carrier.Now)<330*330 && !HoldingGrenade(r.Player));
                if(!backup || Distance3(entry.Now,lane)<160*160)continue;
                AssignEntry(entry,carrier,lane,"entry/lead",nav);
                break;
            }
        }
    }

    private bool AssignEntry(Runner entry,Runner friend,Point goal,string action,Navigation nav)
    {
        int slot=entry.Player.Slot;
        nav.Point(slot,goal);
        if(!nav.IsControlled(slot))return false;
        byte side=entry.Player.TeamNum;
        entryUsed.Add(side);
        openingMoves[slot]=new OpeningMove(entry.Player.PlayerPawn.Raw,side,goal,entry.Now,Server.CurrentTime,action,
            friend.Player.Slot,friend.Player.PlayerPawn.Raw);
        Logger.LogInformation("entry initiative team={Side} slot={Slot} buddy={Friend} action={Action} target={X}/{Y}/{Z}",
            side,slot,friend.Player.Slot,action,goal.X,goal.Y,goal.Z);
        return true;
    }
}
