using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using BotControllerApi;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

namespace ProTeams;

public partial class ProTeamsPlugin
{
    private sealed class Selection { public bool Enabled {get;set;} public string Home {get;set;}=""; public string Away {get;set;}=""; public string? ReplacePlayer {get;set;} }
    private sealed class Catalog { public Team[] Teams {get;set;}=Array.Empty<Team>(); }
    private sealed class MapRecord
    {
        public int Wins {get;set;}
        public int Losses {get;set;}
    }
    private sealed class Team
    {
        public string Id {get;set;}="";
        public string Name {get;set;}="";
        public string ShortName {get;set;}="";
        public int Strength {get;set;}=85;
        public Dictionary<string,MapRecord>? MapRecords {get;set;}
        public int MapAdjustment(string map)
        {
            if (MapRecords?.TryGetValue(map,out var result)!=true || result==null ||
                result.Wins<0 || result.Losses<0) return 0;
            double difference=(double)result.Wins-result.Losses;
            double samples=(double)result.Wins+result.Losses;
            return Math.Clamp((int)Math.Round(6*difference/(samples+3),MidpointRounding.AwayFromZero),-5,5);
        }
        public Member[] Players {get;set;}=Array.Empty<Member>();
        public float OpeningDifference(Member player)
        {
            if (!player.Openings(out int rounds,out int attempts)) return 0;
            double peerRounds=0, peerAttempts=0;
            int peers=0;
            foreach (var other in Players) {
                if (other==player || !other.Openings(out int r,out int a)) continue;
                peerRounds+=r; peerAttempts+=a; peers++;
            }
            if (peers<2) return 0;
            // First kills plus first deaths measure willingness to take the first duel. Shrink
            // toward available teammates over 72 rounds, and limit the effect of extreme samples.
            return (float)Math.Clamp((attempts-rounds*peerAttempts/peerRounds)/(rounds+72d),-.14,.14);
        }
        public bool Valid() => Id.Length>0 && Name.Length is >0 and <=63 && Strength is >=0 and <=100 &&
            Players.Length==5 && Players.All(p=>p.Name.Length is >0 and <=48 && !p.Name.Any(char.IsControl) &&
                SeatPriority(p.Role)<10 && (p.Strength is null or >=0 and <=100)) &&
            Players.Select(p=>p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()==5;
    }
    private sealed class Member
    {
        public string Name {get;set;}="";
        public string Role {get;set;}="";
        public string Detail {get;set;}="";
        public int? Strength {get;set;}
        public JsonElement Stats {get;set;}
        public JsonElement SidePositions {get;set;}
        public bool Openings(out int rounds,out int attempts)
        {
            rounds=0; attempts=0;
            return Stats.ValueKind==JsonValueKind.Object &&
                Stats.TryGetProperty("rounds",out var r) && r.ValueKind==JsonValueKind.Number &&
                r.TryGetInt32(out rounds) && rounds>0 &&
                Stats.TryGetProperty("openingAttempts",out var a) && a.ValueKind==JsonValueKind.Number &&
                a.TryGetInt32(out attempts) && attempts>=0 && attempts<=rounds;
        }
        public string? Position(byte side)
        {
            if (side is not (2 or 3) || SidePositions.ValueKind!=JsonValueKind.Object ||
                !SidePositions.TryGetProperty("basis",out var basis) || basis.ValueKind!=JsonValueKind.String ||
                basis.GetString()!="tournament_analyst" ||
                !SidePositions.TryGetProperty(side==2 ? "t" : "ct",out var v) || v.ValueKind!=JsonValueKind.String) return null;
            string? pos=v.GetString();
            return side==2 ? (pos is "pack" or "lurk" or "flex" ? pos : null)
                : (pos is "anchor" or "rotator" or "mixed" ? pos : null);
        }
    }
    private sealed class Seat(CCSPlayerController p,Team team,int index)
    {
        public readonly Team Team=team;
        public readonly int Index=index;
        public readonly uint Controller=p.EntityHandle.Raw;
        public readonly int Slot=p.Slot;
        public readonly string OriginalName=p.PlayerName, OriginalClan=p.Clan;
        public Member Player=>Team.Players[Index];
        public readonly float OpeningDifference=team.OpeningDifference(team.Players[index]);
        public float EntryInitiative {
            get {
                float prior=Player.Role switch { "entry"=>.62f, "rifle"=>.50f, "lurk"=>.40f, "awp"=>.37f, _=>.36f };
                return Math.Clamp(prior+3.3f*OpeningDifference,.08f,.94f);
            }
        }
        public BotProfilePatch? OriginalProfile;
        public uint ProfilePawn;
        public byte ProfileSide;
        public float VerifiedAt=-10;
        public bool OwnBuyPlan;
        public uint BuyPawn;
        public float WaitForNativeBuy;
        public uint FreezePawn;
        public int FreezeRound=-1;
        public float NextBuyTry;
        public CHandle<CCSWeaponBase>? ReplacedPrimary;

    }
    private static int SeatPriority(string role) => role switch {
        "awp"=>0, "entry"=>1, "support"=>2, "lurk"=>3, "rifle"=>4, _=>10
    };
    private static int[] BotSeatIndexes(Team team, int humans, bool isHome, string? requested)
    {
        var players=team.Players;
        if (humans<=0) return Enumerable.Range(0,players.Length).ToArray();
        int explicitSeat=isHome && !string.IsNullOrWhiteSpace(requested)
            ? Array.FindIndex(players,p=>string.Equals(p.Name,requested.Trim(),StringComparison.OrdinalIgnoreCase))
            : -1;
        return Enumerable.Range(0,players.Length).Where(i=>i!=explicitSeat)
            .OrderBy(i=>SeatPriority(players[i].Role)).ThenBy(i=>i)
            .Take(Math.Max(0,players.Length-humans)).ToArray();
    }
    private static void ApplyName(CCSPlayerController bot,Seat s)
    {
        if (bot.PlayerName!=s.Player.Name) {
            bot.SetFakeClientConVar("name",s.Player.Name);
            bot.PlayerName=s.Player.Name;
            Utilities.SetStateChanged(bot,"CBasePlayerController","m_iszPlayerName");
        }
        if (bot.Clan!=s.Team.ShortName) {
            bot.Clan=s.Team.ShortName;
            Utilities.SetStateChanged(bot,"CCSPlayerController","m_szClan");
        }
    }
    private const BotProfileFields Fields=BotProfileFields.Skill | BotProfileFields.AttackDelay |
        BotProfileFields.ReactionTime | BotProfileFields.Aggression | BotProfileFields.Teamwork;
    private const BotProfileFields TrackingFields=BotProfileFields.LookAccelAtk | BotProfileFields.LookStiffAtk | BotProfileFields.LookDampAtk;
    private static BotProfileFields ReadableTracking(float accel,float stiff,float damp) =>
        (float.IsFinite(accel) ? BotProfileFields.LookAccelAtk : 0) |
        (float.IsFinite(stiff) ? BotProfileFields.LookStiffAtk : 0) |
        (float.IsFinite(damp) ? BotProfileFields.LookDampAtk : 0);

    // Local tuning: strength sets a common baseline; role changes the risk, support and reaction parameters.
    private static BotProfilePatch Style(Seat s, string map)
    {
        int score=Math.Clamp((s.Player.Strength ?? s.Team.Strength)+s.Team.MapAdjustment(map),0,100);
        float f=score/100f;
        var (skill,react,delay,agg,team)= s.Player.Role switch {
            "awp" => (.02f,-.013f,-.018f,.52f,.66f),
            "entry" => (0f,-.008f,-.013f,.91f,.76f),
            "support" => (-.015f,.011f,.007f,.48f,.97f),
            "lurk" => (.005f,.006f,.008f,.62f,.49f),
            _ => (0f,0f,0f,.71f,.80f)
        };
        agg=Math.Clamp(agg+1.15f*s.OpeningDifference,.10f,.98f);
        switch (s.Player.Position(s.ProfileSide)) {
            case "anchor": agg+=.18f*(.33f-agg); break;
            case "rotator": agg+=.14f*(.94f-agg); break;
            case "pack": team+=.22f*(.99f-team); break;
            case "lurk": team+=.22f*(.32f-team); break;
        }
        var profile=new BotProfilePatch {
            Fields=Fields, Skill=Math.Clamp(.54f+.44f*f+skill,0,1),
            ReactionTime=.39f-.19f*f+react, AttackDelay=.23f-.12f*f+delay,
            Aggression=agg, Teamwork=team
        };
        if (s.OriginalProfile is {} baseline && (baseline.Fields&TrackingFields)!=0) {
            // Taking the reference from a randomly assigned native bot made the same professional
            // change style on a new map. These are the most frequent complete triples for
            // RiflePro and SniperPro in the installed High botprofile.db. Save the native
            // values separately. Only own fields we can restore through the public API.
            var (accel,stiff,damp)=s.Player.Role=="awp" ? (20000f,900f,50f) : (5500f,1150f,50f);
            float speed=.60f+.40f*Math.Clamp((score-40f)/60f,0f,1f);
            profile.Fields|=baseline.Fields&TrackingFields;
            profile.LookAccelAtk=accel*speed*speed;
            profile.LookStiffAtk=stiff*speed*speed;
            profile.LookDampAtk=damp*speed;
        }
        return profile;
    }
    private void ApplyProfile(CCSPlayerController p,Seat s)
    {
        if (controller==null) return;
        uint pawn=p.PlayerPawn.Raw;
        if (s.ProfilePawn==pawn && s.ProfileSide==p.TeamNum && Server.CurrentTime-s.VerifiedAt<2f) return;
        s.VerifiedAt=Server.CurrentTime;
        s.ProfilePawn=pawn;
        s.ProfileSide=p.TeamNum;
        if (!controller.GetBotProfile(p.Slot,out var current)) return;
        var tracking=s.Player.Strength.HasValue ? ReadableTracking(current.LookAccelAtk,current.LookStiffAtk,current.LookDampAtk) : 0;
        s.OriginalProfile ??= new BotProfilePatch { Fields=Fields|tracking,Skill=current.Skill,AttackDelay=current.AttackDelay,
            ReactionTime=current.ReactionTime,Aggression=current.Aggression,Teamwork=current.Teamwork,
            LookAccelAtk=current.LookAccelAtk,LookStiffAtk=current.LookStiffAtk,LookDampAtk=current.LookDampAtk };
        var next=Style(s,Server.MapName);
        bool trackingMatches=((next.Fields&BotProfileFields.LookAccelAtk)==0 || Math.Abs(current.LookAccelAtk-next.LookAccelAtk)<.01f) &&
            ((next.Fields&BotProfileFields.LookStiffAtk)==0 || Math.Abs(current.LookStiffAtk-next.LookStiffAtk)<.001f) &&
            ((next.Fields&BotProfileFields.LookDampAtk)==0 || Math.Abs(current.LookDampAtk-next.LookDampAtk)<.001f);
        if (Math.Abs(current.Skill-next.Skill)<.001f && Math.Abs(current.AttackDelay-next.AttackDelay)<.001f &&
            Math.Abs(current.ReactionTime-next.ReactionTime)<.001f && Math.Abs(current.Aggression-next.Aggression)<.001f &&
            Math.Abs(current.Teamwork-next.Teamwork)<.001f && trackingMatches) return;
        if (!controller.SetBotProfile(p.Slot,in next) && !warnedProfile) {
            Logger.LogWarning("BotController could not apply roster profile to slot {Slot}",p.Slot); warnedProfile=true;
        }
    }
    private static string? PreferredPrimary(bool sniper, byte team, int cash, int armour, string? held)
    {
        if (sniper && held != "weapon_awp" && cash >= 4750) return "awp";
        if (held != null) return null;
        int riflePrice = team == 2 ? 2700 : 2900;
        int reserve = (armour >= 80 ? 0 : 1000) + 500;
        return cash >= riflePrice + reserve ? (team == 2 ? "ak47" : "m4a1_silencer") : null;
    }
    private void ClearRolePlan(Seat seat)
    {
        if (!seat.OwnBuyPlan) return;
        var p=Utilities.GetPlayerFromSlot(seat.Slot);
        if (p is { IsValid:true, IsBot:true } && seat.Controller == p.EntityHandle.Raw)
            controller?.ClearBuyPlan(seat.Slot);
        seat.OwnBuyPlan=false;
        seat.WaitForNativeBuy=0;
    }
    private static CBasePlayerWeapon? CurrentPrimary(CCSPlayerPawn? pawn) =>
        pawn?.WeaponServices?.MyWeapons.Select(h=>h.Value).FirstOrDefault(w=>w is {IsValid:true} &&
            w.OwnerEntity.Raw==pawn.EntityHandle.Raw && w.As<CCSWeaponBase>().VData?.GearSlot==gear_slot_t.GEAR_SLOT_RIFLE);
    private void OnAwpPurchased(CCSPlayerController bot,Seat seat)
    {
        if (bot.HasBeenControlledByPlayerThisRound || seat.Player.Role!="awp" ||
            bot.PlayerPawn.Value is not {IsValid:true, InBuyZone:true} pawn) return;
        roleBuys[pawn.EntityHandle.Raw]=3;
        var old=seat.ReplacedPrimary?.Value;
        seat.ReplacedPrimary=null;
        if (old is not {IsValid:true} || old.OwnerEntity.IsValid || old.PrevOwner.Raw!=pawn.EntityHandle.Raw) return;
        // During an upgrade, the engine buys the AWP and drops the old rifle at this bot's feet.
        // Gate only that previous owner's next touch/use; teammates can still collect the rifle.
        float until=Server.CurrentTime + Math.Clamp(ConVar<int>.Find("mp_freezetime")?.Value ?? 15,0,60) + 3f;
        old.NextPrevOwnerTouchTime=Math.Max(old.NextPrevOwnerTouchTime,until);
        old.NextPrevOwnerUseTime=Math.Max(old.NextPrevOwnerUseTime,until);
        Logger.LogInformation("AWP upgrade {Name} previous owner pickup delay for {Item} handle={Handle}",
            seat.Player.Name,old.DesignerName,old.EntityHandle.Raw);
    }
    private void PlanWeapon(CCSPlayerController p, Seat s)
    {
        if (ReservePrimaryForTrade(p)) return;
        var pawn=p.PlayerPawn.Value;
        if (shop==null || pawn?.WeaponServices==null || roleBuys.GetValueOrDefault(pawn.EntityHandle.Raw)>=3 ||
            ConVar<string>.Find("bot_loadout")?.Value is {Length:>0}) return;
        var rules=Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;
        if (rules==null || rules.WarmupPeriod || rules.BuyTimeEnded ||
            (p.TeamNum==2 ? rules.TCantBuy : rules.CTCantBuy)) return;
        uint id=pawn.EntityHandle.Raw;
        if (rules.FreezePeriod) {
            if(s.FreezeRound!=round || s.FreezePawn!=id) {
                s.NextBuyTry=0;
                s.ReplacedPrimary=null;
            }
            s.FreezeRound=round; s.FreezePawn=id;
        } else if (s.FreezeRound!=round || s.FreezePawn!=id || freezeEndedAt<0 ||
            Server.CurrentTime-freezeEndedAt>0.65f) return;
        // CS2 reports a freeze throughout the team intro but rejects shop commands until it finishes.
        if (rules.TeamIntroPeriod || Server.CurrentTime<s.NextBuyTry) return;
        int cash=p.InGameMoneyServices?.Account ?? 0;
        var held=CurrentPrimary(pawn);
        bool sniper=s.Player.Role=="awp" && !HasTransferableTeamAwp(p) &&
            (ConVar<bool>.Find("bot_allow_snipers")?.Value ?? true);
        string? gun=PreferredPrimary(sniper,p.TeamNum,cash,pawn.ArmorValue,held?.DesignerName);
        if (gun=="awp") s.ReplacedPrimary=held==null ? null : new CHandle<CCSWeaponBase>(held.EntityHandle.Raw);
        if (gun==null && (held==null || (cash<4750 && held.DesignerName!="weapon_awp"))) return;
        if (s.OwnBuyPlan && s.BuyPawn!=id) ClearRolePlan(s);
        if (controller!=null) {
            int existing=controller.BuyPlanItemCount(p.Slot);
            if (existing>=0 && !s.OwnBuyPlan) return;
            if (existing<0) {
                // One primary purchase, through the shop below. The pawn-bound plan excludes the stock
                // buyer. Never queue the same gun a second time. Equip armour after the primary.
                bool early = !pawn.InBuyZone && gun!=null;
                s.OwnBuyPlan=controller.SetRoundBuyPlan(p.Slot,id,early ? gun+" vesthelm" : "vesthelm");
                // If the pawn has not entered spawn's buy zone, its one-shot plan can wait for entry.
                // Only retry the local shop after the native plan's three-second expiry.
                s.WaitForNativeBuy=early && s.OwnBuyPlan ? Server.CurrentTime+3.1f : 0;
                s.BuyPawn=id;
            }
        }
        if (gun==null || !pawn.InBuyZone || Server.CurrentTime<s.WaitForNativeBuy) return;
        s.NextBuyTry=Server.CurrentTime+.45f;
        roleBuys[id]=roleBuys.GetValueOrDefault(id)+1;
        shop(p.Slot,gun);
        if (p.InGameMoneyServices!.Account==cash && gun=="m4a1_silencer") { gun="m4a1"; shop(p.Slot,gun); }
        int after=p.InGameMoneyServices.Account;
        if (after>=cash || !pawn.WeaponServices.MyWeapons.Any(h=>h.Value is {IsValid:true} w &&
            w.OwnerEntity.Raw==id && w.As<CCSWeaponBase>().VData?.GearSlot==gear_slot_t.GEAR_SLOT_RIFLE &&
            (gun!="awp" || w.DesignerName=="weapon_awp"))) return;
        roleBuys[id]=3;
        if (!s.OwnBuyPlan && pawn.ArmorValue<80 && p.InGameMoneyServices.Account>=1000)
            shop(p.Slot,"vesthelm");
        Logger.LogInformation("Pro purchase {Name} {Role}: {Item} cash {Before}->{After}",s.Player.Name,s.Player.Role,gun,cash,after);
    }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet=CharSet.Ansi)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool ProPurchase(int slot,[MarshalAs(UnmanagedType.LPStr)] string alias);
    private nint shopLibrary;
    private ProPurchase? shop;
    private void LoadShop()
    {
        if (NativeLibrary.TryLoad(Path.Combine(ModuleDirectory,"native","ProTeamShop.dll"),out shopLibrary) &&
            NativeLibrary.TryGetExport(shopLibrary,"BuyProPrimary",out var entry))
            shop=Marshal.GetDelegateForFunctionPointer<ProPurchase>(entry);
        else Logger.LogWarning("Local team shop unavailable; bots keep the normal engine purchasing behaviour");
    }
    private void Restore(Seat s)
    {
        var p=Utilities.GetPlayerFromSlot(s.Slot);
        if (p is not { IsValid:true, IsBot:true } || p.EntityHandle.Raw!=s.Controller) return;
        if (p.PlayerName==s.Player.Name) {
            p.SetFakeClientConVar("name",s.OriginalName);
            p.PlayerName=s.OriginalName;
            Utilities.SetStateChanged(p,"CBasePlayerController","m_iszPlayerName");
        }
        if (p.Clan==s.Team.ShortName) {
            p.Clan=s.OriginalClan;
            Utilities.SetStateChanged(p,"CCSPlayerController","m_szClan");
        }
        if (s.OriginalProfile is {} saved && controller!=null && !p.HasBeenControlledByPlayerThisRound &&
            p.PlayerPawn.Value is {} pawn && pawn.Bot!=null && pawn.Controller.Raw==p.EntityHandle.Raw)
            controller.SetBotProfile(p.Slot,in saved);
        ClearRolePlan(s);

    }
}
