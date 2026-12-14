using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BotControllerApi;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Commands;
using Microsoft.Extensions.Logging;

namespace ProTeams;

public partial class ProTeamsPlugin : BasePlugin
{
    public override string ModuleName => "Local Pro Teams";
    public override string ModuleVersion => "1.2.1";
    public override string ModuleAuthor => "panhaijin7-ctrl";
    private static ProTeamsPlugin? instance;
    private readonly PluginCapability<IBotControllerApi> capability = new("botcontroller:api");
    private IBotControllerApi? controller;
    private readonly Dictionary<uint, Seat> seats = new();
    private readonly Dictionary<int, Seat> bySlot = new();
    private readonly Dictionary<uint, int> roleBuys = new();
    private Team? home, away;
    private string? replacePlayer;
    private uint primaryController;
    private ulong primarySteam;
    private readonly int[] humanCounts=new int[4];
    private readonly string[] omitted={"-","-","-","-"};
    private bool allowExplicitSeat=true;
    private readonly bool dedicated=Environment.GetCommandLineArgs().Contains("-dedicated",StringComparer.OrdinalIgnoreCase);
    private bool foundHuman;
    private bool worldActive=true;
    private int homeSide = 2;
    private int round;
    private float freezeEndedAt=-10;
    private bool awaitingRoundStart;
    private string? originalCt, originalT, writtenCt, writtenT;
    private (DateTime,DateTime)? configStamp;
    private bool warnedProfile;
    private bool forceConfigRead;
    private readonly bool insecure = Environment.GetCommandLineArgs().Contains("-insecure", StringComparer.OrdinalIgnoreCase);
    private static bool IsLocalCompetitive() => ConVar<int>.Find("game_type")?.Value == 0 &&
        ConVar<int>.Find("game_mode")?.Value == 1 && (ConVar<int>.Find("sv_skirmish_id")?.Value ?? 0) == 0;

    public static bool Loaded => instance!=null;
    public static string? RoleForSlot(int slot) => instance?.bySlot.GetValueOrDefault(slot)?.Player.Role;
    public static float? EntryInitiativeForSlot(int slot) => instance?.bySlot.GetValueOrDefault(slot)?.EntryInitiative;
    public static string? DetailForSlot(int slot) => instance?.bySlot.GetValueOrDefault(slot)?.Player.Detail;
    public static string? NameForSlot(int slot) => instance?.bySlot.GetValueOrDefault(slot)?.Player.Name;
    private static Seat? SeatForController(int slot,uint controllerHandle)
    {
        var seat=instance?.bySlot.GetValueOrDefault(slot);
        return seat!=null && seat.Controller==controllerHandle ? seat : null;
    }
    public static string? NameForController(int slot,uint controllerHandle) => SeatForController(slot,controllerHandle)?.Player.Name;
    public static int? StrengthForController(int slot,uint controllerHandle) => SeatForController(slot,controllerHandle)?.Player.Strength;
    public static bool ReserveAwpCashForSlot(int slot)
    {
        var self=instance;
        if (self?.shop==null || !self.bySlot.TryGetValue(slot,out var seat) || seat.Player.Role!="awp" ||
            !string.IsNullOrWhiteSpace(ConVar<string>.Find("bot_loadout")?.Value) ||
            !(ConVar<bool>.Find("bot_allow_snipers")?.Value ?? true)) return false;
        // Explicit training/admin buy plans have priority over the professional roster.
        if (!seat.OwnBuyPlan && self.controller?.BuyPlanItemCount(slot)>=0) return false;
        var bot=Utilities.GetPlayerFromSlot(slot);
        return bot is {IsValid:true,IsBot:true,PawnIsAlive:true,HasBeenControlledByPlayerThisRound:false} &&
            bot.EntityHandle.Raw==seat.Controller && bot.PlayerPawn.Value is {IsValid:true} pawn &&
            pawn.Controller.Raw==seat.Controller && CurrentPrimary(pawn)?.DesignerName!="weapon_awp" &&
            !self.HasTransferableTeamAwp(bot);
    }

    public override void Load(bool hotReload)
    {
        instance=this; LoadShop();
        RegisterListener<Listeners.OnMapStart>(_ => { Reset(false); worldActive=true; awaitingRoundStart=true; });
        RegisterListener<Listeners.OnMapEnd>(() => { worldActive=false; Reset(false); });
        RegisterEventHandler<EventRoundStart>((e,i) => {
            round++; roleBuys.Clear(); freezeEndedAt=-10; awaitingRoundStart=false;
            Reconcile();
            return HookResult.Continue;
        });
        RegisterEventHandler<EventPlayerSpawn>((e,i) => {
            // The purchase hook executes early during freeze time. Bind a new pawn before that hook.
            if (e.Userid is { IsBot:true }) Reconcile();
            return HookResult.Continue;
        });
        RegisterEventHandler<EventItemPurchase>((e,i) => {
            if (e.Weapon is "awp" or "weapon_awp" && e.Userid is { IsBot: true } p &&
                bySlot.TryGetValue(p.Slot,out var seat)) {
                OnAwpPurchased(p,seat);
                Logger.LogInformation("AWP purchase round={Round} team={Team} seat={Name} role={Role} cash={Cash} tick={Tick}",
                    MatchRound(),seat.Team.Id,seat.Player.Name,seat.Player.Role,p.InGameMoneyServices?.Account,Server.TickCount);
            }
            return HookResult.Continue;
        });
        RegisterEventHandler<EventItemPickup>((e,i) => {
            if (e.Item is "awp" or "weapon_awp" && e.Userid is { IsBot: true } p &&
                bySlot.TryGetValue(p.Slot,out var seat))
                Logger.LogInformation("AWP acquired round={Round} team={Team} seat={Name} role={Role} tick={Tick}",
                    MatchRound(),seat.Team.Id,seat.Player.Name,seat.Player.Role,Server.TickCount);
            return HookResult.Continue;
        });
        RegisterEventHandler<EventRoundFreezeEnd>((e,i) => {
            freezeEndedAt=Server.CurrentTime;
            Reconcile();
            return HookResult.Continue;
        },HookMode.Pre);
        RegisterEventHandler<EventRoundFreezeEnd>((e,i) => {
            foreach (var seat in bySlot.Values) {
                var p=Utilities.GetPlayerFromSlot(seat.Slot);
                if (p is not {IsValid:true,IsBot:true,PawnIsAlive:true}) continue;
                string? held=CurrentPrimary(p.PlayerPawn.Value)?.DesignerName;
                if (seat.Player.Role=="awp" || held=="weapon_awp")
                    Logger.LogInformation("AWP freeze end round={Round} team={Team} seat={Name} role={Role} cash={Cash} primary={Item}",
                        MatchRound(),seat.Team.Id,seat.Player.Name,seat.Player.Role,p.InGameMoneyServices?.Account,held ?? "-");
            }
            return HookResult.Continue;
        });
        RegisterEventHandler<EventRoundEnd>((e,i) => {
            awaitingRoundStart=true;
            foreach (var seat in bySlot.Values) ClearRolePlan(seat);
            return HookResult.Continue;
        });
        AddTimer(.5f, Reconcile,CounterStrikeSharp.API.Modules.Timers.TimerFlags.REPEAT);
        AddCommand("proteams_status","Show current team assignments, roles, cash and applied engine profiles.",Status);
        AddCommand("proteams_reload","Reload local team selections and rosters.",(caller,info) => {
            if (caller != null) return;
            forceConfigRead=true; Reconcile(); Status(caller,info);
        });
    }

    public override void Unload(bool hotReload) { Reset(worldActive && hotReload); worldActive=false; instance=null; shop=null; if(shopLibrary!=0) System.Runtime.InteropServices.NativeLibrary.Free(shopLibrary); }
    private static int MatchRound() =>
        (Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules?.TotalRoundsPlayed ?? 0)+1;

    private void Reset(bool restore)
    {
        ClearTradeState();
        if (restore) {
            foreach(var s in seats.Values) Restore(s);
            if (originalCt!=null && writtenCt!=null && ConVar<string>.Find("mp_teamname_1")?.Value==writtenCt)
                SetCvar("mp_teamname_1",originalCt);
            if (originalT!=null && writtenT!=null && ConVar<string>.Find("mp_teamname_2")?.Value==writtenT)
                SetCvar("mp_teamname_2",originalT);
            originalCt=originalT=writtenCt=writtenT=null;
        }
        seats.Clear(); bySlot.Clear(); roleBuys.Clear();
        home=away=null; replacePlayer=null; allowExplicitSeat=true; primaryController=0; primarySteam=0; foundHuman=false; homeSide=2; configStamp=null;
        Array.Clear(humanCounts); Array.Fill(omitted,"-");
    }

    private bool ReadSelection()
    {
        string entry=Path.Combine(ModuleDirectory,"selection.json");
        string db=Path.Combine(ModuleDirectory,"teams.json");
        var stamp=(File.GetLastWriteTimeUtc(entry),File.GetLastWriteTimeUtc(db));
        if (!forceConfigRead && configStamp==stamp) return home!=null;
        forceConfigRead=false;
        try {
            if (!File.Exists(entry)) { Reset(true); configStamp=stamp; return false; }
            var opt=new JsonSerializerOptions { PropertyNameCaseInsensitive=true };
            var sel=JsonSerializer.Deserialize<Selection>(File.ReadAllText(entry),opt);
            if (sel == null) throw new InvalidDataException("selection is empty");
            if (!sel.Enabled) { Reset(true); configStamp=stamp; return false; }
            if (sel.Home == sel.Away) throw new InvalidDataException("select two different teams");
            string? specified=string.IsNullOrWhiteSpace(sel.ReplacePlayer)?null:sel.ReplacePlayer.Trim();
            if (configStamp?.Item2==stamp.Item2 && home!=null && away!=null &&
                string.Equals(home.Id,sel.Home,StringComparison.OrdinalIgnoreCase) &&
                string.Equals(away.Id,sel.Away,StringComparison.OrdinalIgnoreCase)) {
                replacePlayer=specified; configStamp=stamp; return true;
            }
            var data=JsonSerializer.Deserialize<Catalog>(File.ReadAllText(db),opt);
            var teams=data?.Teams.ToDictionary(t=>t.Id,StringComparer.OrdinalIgnoreCase) ??
                throw new InvalidDataException("missing teams");
            if (!teams.TryGetValue(sel.Home,out var selectedHome) ||
                !teams.TryGetValue(sel.Away,out var selectedAway) || selectedHome==selectedAway)
                throw new InvalidDataException("unknown or identical team");
            if (!selectedHome.Valid() || !selectedAway.Valid()) throw new InvalidDataException("invalid five-player roster");
            bool sideChanged=home==null || home.Id!=selectedHome.Id || away?.Id!=selectedAway.Id;
            var oldHomeSide=homeSide; var hadHuman=foundHuman; var previousController=primaryController; var previousSteam=primarySteam;
            Reset(true);
            if (!sideChanged) { homeSide=oldHomeSide; foundHuman=hadHuman; primaryController=previousController; primarySteam=previousSteam; }
            originalCt=ConVar<string>.Find("mp_teamname_1")?.Value;
            originalT=ConVar<string>.Find("mp_teamname_2")?.Value;
            home=selectedHome; away=selectedAway; replacePlayer=specified; configStamp=stamp;
            Logger.LogInformation("Roster active: {Home} vs {Away}",home.Name,away.Name);
        } catch (Exception ex) {
            if (configStamp != stamp) Logger.LogWarning("Could not read team selection: {Message}",ex.Message);
            configStamp=stamp;
        }
        return home!=null;
    }

    private static void SetCvar(string name,string value)
    {
        var cv=ConVar<string>.Find(name);
        if (cv!=null && cv.Value!=value) cv.Value=value;
    }

    private void Reconcile()
    {
        if (!worldActive) return;
        if (!insecure || !IsLocalCompetitive()) { if(home!=null || writtenCt!=null || writtenT!=null) Reset(true); return; }
        if (!ReadSelection()) return;
        try { controller ??= capability.Get(); } catch(KeyNotFoundException) { }
        // A local listen server's connected-client list may omit its bots. The controller entities
        // include them. Only participating humans occupy seats; spectators and HLTV never do.
        var controllers=Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller")
            .Where(p=>p.IsValid && !p.IsHLTV && (p.IsBot || p.Connected==PlayerConnectedState.Connected))
            .OrderBy(p=>p.Slot).ToArray();
        var people=controllers.Where(p=>p.TeamNum is 2 or 3).ToArray();
        var humans=people.Where(p=>!p.IsBot).ToArray();
        var localOwner=dedicated?null:controllers.FirstOrDefault(p=>p.Slot==0 && !p.IsBot);
        var host=localOwner!=null ? (localOwner.TeamNum is 2 or 3 ? localOwner : null)
            : foundHuman ? humans.FirstOrDefault(p=>p.EntityHandle.Raw==primaryController ||
                (primarySteam!=0 && p.SteamID==primarySteam))
            : humans.FirstOrDefault();
        // Spectating or disconnected owners reserve no seat for other humans in their place.
        allowExplicitSeat=CanUseRequestedSeat(localOwner!=null,foundHuman,host!=null);
        int same=0,swapped=0;
        foreach(var p in people) {
            if (!seats.TryGetValue(p.EntityHandle.Raw,out var s)) continue;
            if ((p.TeamNum==homeSide)==(s.Team.Id==home!.Id)) same++; else swapped++;
        }
        homeSide=ResolveHomeSide(homeSide,host?.TeamNum,same,swapped);
        if (host!=null) {
            foundHuman=true; primaryController=host.EntityHandle.Raw; primarySteam=host.SteamID;
        }        writtenCt=(homeSide==3?home:away)!.Name; writtenT=(homeSide==2?home:away)!.Name;
        SetCvar("mp_teamname_1",writtenCt); SetCvar("mp_teamname_2",writtenT);

        var liveKeys=people.Select(p=>p.EntityHandle.Raw).ToHashSet();
        foreach(var key in seats.Keys.Where(k=>!liveKeys.Contains(k)).ToArray()) {
            Restore(seats[key]); seats.Remove(key);
        }
        bySlot.Clear();
        foreach(int side in new[]{2,3}) {
            var members=people.Where(p=>p.TeamNum==side).ToArray();
            ReconcileSide(side,members.Where(p=>p.IsBot).ToArray(),members.Count(p=>!p.IsBot),side==homeSide);
        }
    }

    private static bool CanUseRequestedSeat(bool hasLocalOwner,bool hadPrimary,bool primaryPresent)
        => primaryPresent || (!hasLocalOwner && !hadPrimary);

    private static int ResolveHomeSide(int current, byte? primarySide, int same, int swapped)
    {
        if (primarySide is 2 or 3) return primarySide.Value;
        return swapped>=2 && swapped>same ? 5-current : current;
    }

    private void ReconcileSide(int side, CCSPlayerController[] bots, int humans, bool isHome)
    {
        var team=isHome?home:away;
        if (team==null || side is not (2 or 3)) return;
        var available=BotSeatIndexes(team,humans,isHome && allowExplicitSeat,replacePlayer).ToHashSet();
        humanCounts[side]=humans;
        string[] open=team.Players.Where((p,i)=>!available.Contains(i)).Select(p=>p.Name).ToArray();
        omitted[side]=open.Length==0?"-":string.Join(",",open);

        var here=bots.Select(p=>p.EntityHandle.Raw).ToHashSet();
        foreach(var s in seats.Values.Where(s=>s.Team.Id==team.Id && !here.Contains(s.Controller)).ToArray()) {
            Restore(s); seats.Remove(s.Controller); bySlot.Remove(s.Slot);
        }
        foreach(var bot in bots) {
            if (!seats.TryGetValue(bot.EntityHandle.Raw,out var s)) continue;
            if (s.Team.Id==team.Id && available.Remove(s.Index)) continue;
            Restore(s); seats.Remove(s.Controller); bySlot.Remove(s.Slot);
        }
        foreach(var bot in bots) {
            if (!seats.TryGetValue(bot.EntityHandle.Raw,out var s)) {
                if (available.Count==0) continue;
                int n=available.Min(); available.Remove(n);
                s=new Seat(bot,team,n); seats[bot.EntityHandle.Raw]=s;
            }
            bySlot[bot.Slot]=s;
        }
        // Respawn callbacks can run before round_start in the same tick; use the new round's
        // roster and buy plans for both the trade and the purchase that follows it.
        if(!awaitingRoundStart) TryTradeForAwper(side,bots);
        foreach(var bot in bots) {
            if (!bySlot.TryGetValue(bot.Slot,out var s)) continue;
            if (bot.HasBeenControlledByPlayerThisRound) continue;
            ApplyName(bot,s);
            var pawn=bot.PlayerPawn.Value;
            if (pawn==null || !bot.PawnIsAlive || pawn.Bot==null || !pawn.Controller.IsValid ||
                pawn.Controller.Raw!=bot.EntityHandle.Raw) continue;
            ApplyProfile(bot,s);
            if(!awaitingRoundStart) PlanWeapon(bot,s);
        }
    }
    private void Status(CCSPlayerController? caller, CommandInfo cmd)
    {
        if (caller!=null) return;
        string map=Server.MapName;
        cmd.ReplyToCommand($"[ProTeams] active={home!=null} home={home?.Id} side={homeSide} away={away?.Id} bots={bySlot.Count} map={map} home_map_adjust={home?.MapAdjustment(map):+0;-0;0} away_map_adjust={away?.MapAdjustment(map):+0;-0;0} replace_requested={replacePlayer ?? "auto"} owner_eligible={allowExplicitSeat} home_humans={humanCounts[homeSide]} home_replaced={omitted[homeSide]} away_humans={humanCounts[5-homeSide]} away_replaced={omitted[5-homeSide]}");
        foreach (var (slot,s) in bySlot.OrderBy(p=>p.Key)) {
            var p=Utilities.GetPlayerFromSlot(slot);
            if (p is not { IsValid:true,IsBot:true } || p.EntityHandle.Raw!=s.Controller) continue;
            var held=CurrentPrimary(p.PlayerPawn.Value);
            bool ownsPawn=!p.HasBeenControlledByPlayerThisRound && p.PawnIsAlive &&
                p.PlayerPawn.Value is {IsValid:true} own && own.Controller.Raw==s.Controller;
            string profile=ownsPawn && controller!=null && controller.GetBotProfile(slot,out var stat)
                ? $"skill={stat.Skill:F2} reaction={stat.ReactionTime:F3} attack={stat.AttackDelay:F3} aggression={stat.Aggression:F3} teamwork={stat.Teamwork:F3} look_accel_atk={stat.LookAccelAtk:F1} look_stiff_atk={stat.LookStiffAtk:F2} look_damp_atk={stat.LookDampAtk:F2}"
                : "profile=unavailable";
            string opening=s.Player.Openings(out int r,out int a) ? $"{a}/{r}" : "-";
            cmd.ReplyToCommand($"[ProTeams] slot={slot} team={s.Team.Id} side={p.TeamNum} name={s.Player.Name} role={s.Player.Role} {profile} cash={p.InGameMoneyServices?.Account} primary={held?.DesignerName ?? "-"} opening={opening} entry_initiative={s.EntryInitiative:F3} side_position={s.Player.Position(p.TeamNum) ?? "-"} seat={s.Player.Name} controller={s.Controller} pawn={p.PlayerPawn.Raw} display={p.PlayerName}");
        }
    }
}
