using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private sealed record RosterApi(Func<int,string?> Role, Func<int,string?> Detail, Func<int,float?>? EntryInitiative, Func<int,uint,string?>? NameForController);
    private RosterApi[] rosters=Array.Empty<RosterApi>();
    private float nextRoleLookup=-1;
    private RosterApi? RosterFor(int slot)
    {
        if (Server.CurrentTime>=nextRoleLookup || nextRoleLookup-Server.CurrentTime>3)
        {
            nextRoleLookup=Server.CurrentTime+2;
            var current=new List<RosterApi>();
            foreach(var assembly in AppDomain.CurrentDomain.GetAssemblies().Reverse().Where(a=>a.GetName().Name=="ProTeams"))
            {
                var type=assembly.GetType("ProTeams.ProTeamsPlugin");
                var role=type?.GetMethod("RoleForSlot",BindingFlags.Static|BindingFlags.Public);
                var detail=type?.GetMethod("DetailForSlot",BindingFlags.Static|BindingFlags.Public);
                var identity=type?.GetMethod("NameForController",BindingFlags.Static|BindingFlags.Public);
                var initiative=type?.GetMethod("EntryInitiativeForSlot",BindingFlags.Static|BindingFlags.Public);
                if(role!=null && detail!=null) current.Add(new RosterApi(role.CreateDelegate<Func<int,string?>>(),
                    detail.CreateDelegate<Func<int,string?>>(),initiative?.CreateDelegate<Func<int,float?>>(),
                    identity?.CreateDelegate<Func<int,uint,string?>>()));
            }
            rosters=current.ToArray();
        }
        // An unloaded plugin can still have an assembly in the process. Its public role API
        // returns null after Unload, while the current assembly owns this player's live seat.
        return rosters.FirstOrDefault(api=>api.Role(slot)!=null);
    }
    // Native display names can be restored mid-round. Use only the live roster
    // seat for this controller so reconnecting players cannot inherit its name.
    private string ReportName(CCSPlayerController? p)
    {
        if(p is not {IsValid:true}) return "队友";
        var name=p.IsBot ? RosterFor(p.Slot)?.NameForController?.Invoke(p.Slot,p.EntityHandle.Raw) : null;
        return string.IsNullOrWhiteSpace(name) ? p.PlayerName : name;
    }
    private string? ProRole(int slot) => RosterFor(slot)?.Role(slot);

    private sealed record SoloLurk(int Slot,uint Pawn,float Until);
    private SoloLurk? lurk;
    private readonly Dictionary<int,(uint Pawn,float Until)> recentShots = new();
    private bool playerDirectedT, lurkUsed;
    private float lurkOpens=float.PositiveInfinity;
    private void ClearLurkRound()
    {
        StopLurk("round");
        recentShots.Clear();
        playerDirectedT=false; lurkUsed=false; lurkOpens=float.PositiveInfinity;
    }
    private void StopLurk(string why)
    {
        if(lurk==null)return;
        var old=lurk;
        lurk=null;
        // Release before a player instruction can take ownership of the same slot.
        Nav()?.Release(old.Slot);
        Logger.LogInformation("lurk release slot={Slot} reason={Reason}",old.Slot,why);
    }
    private void RecordGunshot(CCSPlayerController player)
    {
        if (player.TeamNum is not (2 or 3)) return;
        var active = player.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value;
        if (active is not {IsValid:true} || active.As<CCSWeaponBase>().VData?.GearSlot is not
            (gear_slot_t.GEAR_SLOT_RIFLE or gear_slot_t.GEAR_SLOT_PISTOL)) return;
        recentShots[player.Slot] = (player.PlayerPawn.Raw, Server.CurrentTime + 1.25f);
    }
    private bool Fighting(CCSPlayerController player)
    {
        var bot=player.PlayerPawn.Value?.Bot;
        return bot==null || bot.IsEnemyVisible || bot.IsAttacking || bot.IsAimingAtEnemy ||
            (recentShots.TryGetValue(player.Slot,out var shot) && shot.Pawn==player.PlayerPawn.Raw && Server.CurrentTime<shot.Until);
    }
    private static bool HoldingGrenade(CCSPlayerController player)
    {
        var item=player.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value;
        return item is {IsValid:true} && item.As<CCSWeaponBase>().VData?.GearSlot==gear_slot_t.GEAR_SLOT_GRENADES;
    }
    private static bool Arming() => Utilities.FindAllEntitiesByDesignerName<CC4>("weapon_c4")
        .Any(b=>b.IsValid && b.StartedArming);
    private void UpdateLurk()
    {
        float now=Server.CurrentTime;
        if (lurk==null && (lurkUsed || openingUsed.Contains(2) || now < lurkOpens || now > lurkOpens+14)) return;
        if (betweenRounds || playerDirectedT || pending.ContainsKey(2) || plans.ContainsKey(2) || waitingWave.Count!=0 || IsTCommittedToSite() ||
            Rules() is not { WarmupPeriod:false, FreezePeriod:false, BombPlanted:false })
        { StopLurk("round or call"); return; }
        var nav=Nav();
        if(nav==null)return;
        if (lurk is {} active)
        {
            var p=Utilities.GetPlayerFromSlot(active.Slot);
            if (p==null || !IsAvailableBot(p) || p.TeamNum!=2 || p.PlayerPawn.Raw!=active.Pawn || ProRole(p.Slot)!="lurk" ||
                CarriesC4(p) || Fighting(p) || HoldingGrenade(p) || Arming() || now>active.Until || !nav.IsControlled(p.Slot))
                StopLurk("combat, objective, arrival or expiry");
            return;
        }
        var route=MapRoutes();
        if(route==null || Arming())return;
        var side=Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller")
            .Where(p=>p.IsValid && p.TeamNum==2 && p.PawnIsAlive && p.PlayerPawn.Value is {IsValid:true,Health:>0,AbsOrigin:not null}).ToArray();
        var flank=side.Where(p=>!Reserved(p.Slot) && IsAvailableBot(p) && ProRole(p.Slot)=="lurk" && !CarriesC4(p) &&
                !nav.IsControlled(p.Slot) && !Fighting(p) && !HoldingGrenade(p))
            .OrderBy(p=>p.Slot).FirstOrDefault();
        var carrier=side.FirstOrDefault(CarriesC4);
        if(flank==null || carrier==null || side.Length<3)return;
        var main=side.Where(p=>p.Slot!=flank.Slot).Select(p=>Point.At(p.PlayerPawn.Value!.AbsOrigin!)).ToArray();
        var bomb=Point.At(carrier.PlayerPawn.Value!.AbsOrigin!);
        float Travel(Point waypoint) => bomb.Distance2(waypoint) + main.Average(p=>p.Distance2(waypoint));
        // Take the other approach to the site suggested by the carrier and the main group.
        // This uses teammate positions only. Neither enemy positions nor the bombsite are forced.
        var lanes=new[]{route.A1,route.A2,route.B1,route.B2};
        int nearer=Enumerable.Range(0,lanes.Length).MinBy(i=>Travel(lanes[i]));
        var target=lanes[nearer ^ 1];
        nav.Point(flank.Slot,target);
        if(!nav.IsControlled(flank.Slot))return;
        lurkUsed=true;
        lurk=new SoloLurk(flank.Slot,flank.PlayerPawn.Raw,now+14);
        Logger.LogInformation("lurk start map={Map} slot={Slot} site={Site} x={X} y={Y} z={Z}",
            Server.MapName,flank.Slot,nearer<2?"A":"B",target.X,target.Y,target.Z);
    }
}
