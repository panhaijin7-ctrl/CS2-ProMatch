using System.IO;
using System.Runtime.InteropServices;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

namespace BotBuyPatch;

public sealed partial class BotBuyPatch
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool BuyRifle(int slot, [MarshalAs(UnmanagedType.LPStr)] string alias);

    private nint rifleLibrary;
    private BuyRifle? rifleShop;
    private int giftRound;
    private int dropScanTick;
    private readonly Dictionary<uint, float> humanDropSeenAt = new();
    private readonly HashSet<uint> humanDropClaimedHandles = new();

    public override void Load(bool hotReload)
    {
        budgetOwner=this;
        ObserveRounds();
        RegisterListener<Listeners.OnTick>(TickHumanDropPickup);
        var path = Path.Combine(ModuleDirectory, "native", "RifleShop.dll");
        if (NativeLibrary.TryLoad(path, out rifleLibrary) &&
            NativeLibrary.TryGetExport(rifleLibrary, "BuyRifle", out var entry))
            rifleShop = Marshal.GetDelegateForFunctionPointer<BuyRifle>(entry);
        else
            Logger.LogWarning("Team rifle purchasing unavailable: {Path}", path);
    }

    public override void Unload(bool hotReload)
    {
        EndProPlans();
        if(ReferenceEquals(budgetOwner,this))budgetOwner=null;
        giftRound++;
        humanDropSeenAt.Clear();
        humanDropClaimedHandles.Clear();
        rifleShop = null;
        if (rifleLibrary != 0) NativeLibrary.Free(rifleLibrary);
        rifleLibrary = 0;
    }

    private static CCSGameRules? GiftRules() => Utilities
        .FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;

    private static bool GiftPlayer(CCSPlayerController p) =>
        p.IsValid && !p.IsHLTV && !p.ControllingBot && p.PawnIsAlive && p.TeamNum is 2 or 3 &&
        p.Connected == PlayerConnectedState.Connected && p.InGameMoneyServices != null &&
        p.PlayerPawn.Value is { IsValid: true, AbsOrigin: not null, ItemServices: not null, WeaponServices: not null } pawn &&
        pawn.Controller.Raw == p.EntityHandle.Raw && p.Pawn.Raw == pawn.EntityHandle.Raw;

    private static CBasePlayerWeapon? HeldPrimary(CCSPlayerController p) =>
        p.PlayerPawn.Value?.WeaponServices?.MyWeapons.Select(h => h.Value)
            .FirstOrDefault(w => w is { IsValid: true } &&
                w.As<CCSWeaponBase>().VData?.GearSlot == gear_slot_t.GEAR_SLOT_RIFLE &&
                w.OwnerEntity.Raw == p.PlayerPawn.Raw);

    // No donations mid-round, to takeover pawns or newly spawned replacements.
    private void ScheduleRifleGifts(List<CCSPlayerController> players)
    {
        int round = ++giftRound;
        humanDropClaimedHandles.Clear();
        if (rifleShop == null || IsFirstRoundOfHalf() ||
            ConVar<int>.Find("game_type")?.Value != 0 || ConVar<int>.Find("game_mode")?.Value != 1 ||
            GiftRules() is not { WarmupPeriod: false }) return;
        var original = players.Where(GiftPlayer)
            .Select(p => (Player: p, Pawn: p.PlayerPawn.Raw, Birth: p.PawnLifetimeStart)).ToArray();
        AddTimer(1.6f, () =>
        {
            if (round != giftRound || GiftRules() is not { WarmupPeriod: false, FreezePeriod: true }) return;
            var eligible = original.Where(e => GiftPlayer(e.Player) && e.Player.PlayerPawn.Raw == e.Pawn &&
                e.Player.PawnLifetimeStart == e.Birth && e.Player.PlayerPawn.Value!.InBuyZone).Select(e => e.Player).ToList();
            foreach (var team in eligible.GroupBy(p => p.TeamNum))
                ShareOnTeam(round, team.ToList(), eligible);
        }, TimerFlags.STOP_ON_MAPCHANGE);
    }

    private static int Balance(CCSPlayerController p) => p.InGameMoneyServices!.Account;

    private static bool ClearPickupSpace(CCSPlayerController player, List<CCSPlayerController> players)
    {
        var pos = player.PlayerPawn.Value!.AbsOrigin!;
        // Auto-pickup must not route either weapon to someone stacked on this spawn.
        foreach (var other in players)
        {
            if (other.Slot == player.Slot || !GiftPlayer(other)) continue;
            var o = other.PlayerPawn.Value!.AbsOrigin!;
            float dx = o.X - pos.X, dy = o.Y - pos.Y;
            if (Math.Abs(o.Z - pos.Z) < 66 && dx * dx + dy * dy < 38 * 38) return false;
        }
        return true;
    }

    private void ShareOnTeam(int round, List<CCSPlayerController> team, List<CCSPlayerController> all)
    {
        bool ct = team[0].TeamNum == 3;
        int riflePrice = ct ? 2900 : 2700;
        // Leave enough balance after purchase for utility, armour repair or the next round.
        var donors = team.Where(p => p.IsBot && !p.HasBeenControlledByPlayerThisRound && p.PlayerPawn.Value!.ArmorValue >= 50 &&
                !ReserveAwpBudget(p,riflePrice) && budgets.TryGetValue(p.Slot,out var budget) && budget.Kind is not ("save" or "partial") &&
                Balance(p) >= riflePrice + 1400 && HeldPrimary(p) != null && ClearPickupSpace(p, all))
            .OrderByDescending(Balance).ToList();
        var recipients = team.Where(p => Balance(p) < riflePrice && HeldPrimary(p) == null &&
                ClearPickupSpace(p, all))
            .OrderBy(p => p.IsBot).ThenBy(Balance).ToList();
        // Each donor spends and each recipient receives at most once per round.
        for (int i = 0; i < Math.Min(donors.Count, recipients.Count); i++)
            PurchaseAndHandOff(round, donors[i], recipients[i], ct);
    }

    private void PurchaseAndHandOff(int round, CCSPlayerController donor, CCSPlayerController recipient, bool ct)
    {
        var original = HeldPrimary(donor);
        if (original == null || HeldPrimary(recipient) != null) return;
        var giver = donor.PlayerPawn.Value!;
        var target = recipient.PlayerPawn.Value!;
        var items = giver.ItemServices!.As<CCSPlayer_ItemServices>();
        int before = Balance(donor);
        CBasePlayerWeapon? purchased = null;
        try
        {
            // The shop declines a duplicate rifle while its owner is holding the first.
            // Park that exact entity, buy through the player's shop and return both in this same tick.
            items.DropActivePlayerWeapon(original);
            if (original.OwnerEntity.IsValid) return;
            rifleShop!(donor.Slot, ct ? "m4a1_silencer" : "ak47");
            purchased = HeldPrimary(donor);
            if (purchased == null && ct && Balance(donor) == before)
            {
                rifleShop!(donor.Slot, "m4a1");
                purchased = HeldPrimary(donor);
            }
            if (purchased == null || purchased.EntityHandle.Raw == original.EntityHandle.Raw ||
                Balance(donor) >= before) return;
            items.DropActivePlayerWeapon(purchased);
            if (!purchased.OwnerEntity.IsValid) PlaceForPickup(purchased, target);
        }
        finally
        {
            if (original.IsValid && !original.OwnerEntity.IsValid)
                PlaceForPickup(original, giver);
            TrackPickup(round, original, donor, giver, null, 0);
        }
        if (purchased != null)
        {
            int paid = before - Balance(donor);
            TrackPickup(round, purchased, recipient, target, donor, paid);
        }
    }

    private static void PlaceForPickup(CBasePlayerWeapon weapon, CCSPlayerPawn pawn)
    {
        var pos = pawn.AbsOrigin!;
        var rifle = weapon.As<CCSWeaponBase>();
        rifle.RequireUseToTouch = false;
        rifle.NextOwnerTouchTime = 0;
        rifle.NextPrevOwnerTouchTime = 0;
        rifle.NextPrevOwnerUseTime = 0;
        weapon.Teleport(new Vector(pos.X, pos.Y, pos.Z + 15), null, new Vector(0, 0, 0));
        weapon.AcceptInput("Use", pawn, pawn);
    }

    private void TrackPickup(int round, CBasePlayerWeapon weapon, CCSPlayerController owner,
        CCSPlayerPawn intendedPawn, CCSPlayerController? donor, int paid, int attempt = 0)
    {
        AddTimer(0.12f, () =>
        {
            if (round != giftRound || !weapon.IsValid || !GiftPlayer(owner) || !intendedPawn.IsValid ||
                owner.PlayerPawn.Raw != intendedPawn.EntityHandle.Raw) return;
            if (weapon.OwnerEntity.Raw == owner.PlayerPawn.Raw)
            {
                if (donor is { IsValid: true })
                {
                    Logger.LogInformation("Rifle gift to {Recipient} from {Donor}: {Rifle} handle {Handle}, paid {Amount}",
                        owner.PlayerName, donor.PlayerName, weapon.DesignerName, weapon.EntityHandle.Raw, paid);
                    if (!owner.IsBot) owner.PrintToChat($"[人机] {donor.PlayerName} 给你发了一把{(owner.TeamNum == 2 ? " AK-47" : " M4")}。");
                }
                return;
            }
            if (attempt < 4 && !weapon.OwnerEntity.IsValid && HeldPrimary(owner) == null &&
                intendedPawn.InBuyZone && GiftRules()?.FreezePeriod == true)
            {
                PlaceForPickup(weapon, intendedPawn);
                TrackPickup(round, weapon, owner, intendedPawn, donor, paid, attempt + 1);
            }
            else Logger.LogWarning("Rifle pickup not confirmed for {Name}, handle {Handle}", owner.PlayerName, weapon.EntityHandle.Raw);
        }, TimerFlags.STOP_ON_MAPCHANGE);
    }

    private static int WeaponTier(CBasePlayerWeapon? w)
    {
        if (w == null || !w.IsValid) return 0;
        return w.DesignerName switch
        {
            "weapon_awp" => 5,
            "weapon_ak47" or "weapon_m4a1" or "weapon_m4a1_silencer" or "weapon_aug" or "weapon_sg556" => 4,
            "weapon_galilar" or "weapon_famas" or "weapon_ssg08" => 3,
            "weapon_p90" or "weapon_mp9" or "weapon_mac10" or "weapon_mp7" or "weapon_mp5sd" or "weapon_ump45" or "weapon_bizon" => 2,
            "weapon_nova" or "weapon_xm1014" or "weapon_mag7" or "weapon_sawedoff" => 1,
            _ => 0
        };
    }

    private static string FriendlyWeaponName(CBasePlayerWeapon w)
    {
        var def = (CounterStrikeSharp.API.Modules.Entities.Constants.ItemDefinition)
            w.As<CCSWeaponBase>().AttributeManager.Item.ItemDefinitionIndex;
        if (def == CounterStrikeSharp.API.Modules.Entities.Constants.ItemDefinition.M4A1_S) return "M4A1-S";
        if (def == CounterStrikeSharp.API.Modules.Entities.Constants.ItemDefinition.M4A4) return "M4A4";
        return w.DesignerName switch
        {
            "weapon_ak47" => "AK-47",
            "weapon_awp" => "AWP",
            "weapon_galilar" => "Galil AR",
            "weapon_famas" => "FAMAS",
            "weapon_aug" => "AUG",
            "weapon_sg556" => "SG 553",
            "weapon_ssg08" => "SSG 08",
            "weapon_mp9" => "MP9",
            "weapon_mac10" => "MAC-10",
            _ => w.DesignerName.Replace("weapon_", "").ToUpperInvariant()
        };
    }

    private static readonly string[] ScannablePrimaryNames =
    {
        "weapon_awp", "weapon_ak47", "weapon_m4a1", "weapon_m4a1_silencer",
        "weapon_aug", "weapon_sg556", "weapon_galilar", "weapon_famas",
        "weapon_ssg08", "weapon_p90", "weapon_mp9", "weapon_mac10",
        "weapon_mp7", "weapon_mp5sd", "weapon_ump45", "weapon_bizon"
    };

    private static List<CCSWeaponBase> FindDroppedPrimaries(int minTier)
    {
        var result = new List<CCSWeaponBase>();
        foreach (var designer in ScannablePrimaryNames)
        {
            foreach (var w in Utilities.FindAllEntitiesByDesignerName<CCSWeaponBase>(designer))
            {
                if (w == null || !w.IsValid || w.OwnerEntity.IsValid || w.AbsOrigin == null) continue;
                if (w.VData?.GearSlot != gear_slot_t.GEAR_SLOT_RIFLE) continue;
                if (WeaponTier(w) < minTier) continue;
                result.Add(w);
            }
        }
        return result;
    }

    // Automatically hand human-dropped primary weapons in spawn/buyzone to a nearby broke bot teammate.
    private void TickHumanDropPickup()
    {
        if ((++dropScanTick & 15) != 0) return;
        var rules = GiftRules();
        if (rules == null || rules.WarmupPeriod || (!rules.FreezePeriod && rules.BuyTimeEnded))
        {
            if (humanDropSeenAt.Count > 0) humanDropSeenAt.Clear();
            return;
        }

        var players = Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller")
            .Where(GiftPlayer).ToList();
        var humans = players.Where(p => !p.IsBot && p.PlayerPawn.Value!.InBuyZone).ToList();
        if (humans.Count == 0) return;

        float now = Server.CurrentTime;
        var seenThisTick = new HashSet<uint>();
        var humanByPawn = humans.ToDictionary(h => h.PlayerPawn.Raw, h => h);

        foreach (var weapon in FindDroppedPrimaries(2))
        {
            int droppedTier = WeaponTier(weapon);

            uint prevRaw = weapon.PrevOwner.Raw;
            if (!humanByPawn.TryGetValue(prevRaw, out var human)) continue;
            if (weapon.AbsOrigin == null) continue;

            uint handle = weapon.EntityHandle.Raw;
            if (humanDropClaimedHandles.Contains(handle)) continue;
            seenThisTick.Add(handle);
            if (!humanDropSeenAt.TryGetValue(handle, out float firstSeen))
            {
                humanDropSeenAt[handle] = now;
                continue;
            }
            // Wait briefly so the human player isn't mid-swap, unless they already hold another primary.
            bool humanHasPrimary = HeldPrimary(human) != null;
            var hPos = human.PlayerPawn.Value!.AbsOrigin!;
            var wPos = weapon.AbsOrigin;
            float distFromHuman2 = (hPos.X - wPos.X) * (hPos.X - wPos.X) + (hPos.Y - wPos.Y) * (hPos.Y - wPos.Y);
            if (!humanHasPrimary && distFromHuman2 < 70f * 70f && now - firstSeen < 1.2f) continue;
            if (now - firstSeen < 0.45f) continue;

            bool isDroppedAwp = weapon.DesignerName == "weapon_awp";
            // Find best eligible bot teammate in buyzone within 650u (prioritize dedicated AWPer when AWP is dropped!).
            var candidates = players.Where(b =>
                b.IsBot && b.TeamNum == human.TeamNum && b.PlayerPawn.Value!.InBuyZone &&
                !b.HasBeenControlledByPlayerThisRound &&
                ClearPickupSpace(b, players) &&
                WeaponTier(HeldPrimary(b)) < droppedTier &&
                (b.PlayerPawn.Value.AbsOrigin!.X - wPos.X) * (b.PlayerPawn.Value.AbsOrigin!.X - wPos.X) +
                (b.PlayerPawn.Value.AbsOrigin!.Y - wPos.Y) * (b.PlayerPawn.Value.AbsOrigin!.Y - wPos.Y) <= 650f * 650f)
                .OrderBy(b => isDroppedAwp && RosterRole(b) == "awp" ? 0 : 1)
                .ThenBy(b => WeaponTier(HeldPrimary(b)))
                .ThenBy(b =>
                {
                    var bp = b.PlayerPawn.Value!.AbsOrigin!;
                    return (bp.X - wPos.X) * (bp.X - wPos.X) + (bp.Y - wPos.Y) * (bp.Y - wPos.Y);
                })
                .ToList();

            var recipient = candidates.FirstOrDefault();
            if (recipient == null) continue;

            var botPawn = recipient.PlayerPawn.Value!;
            var existing = HeldPrimary(recipient);
            if (existing != null)
            {
                // Drop the weaker SMG/shotgun before picking up the human's gifted rifle.
                botPawn.ItemServices!.As<CCSPlayer_ItemServices>().DropActivePlayerWeapon(existing);
                if (HeldPrimary(recipient) != null) continue;
            }

            PlaceForPickup(weapon, botPawn);
            humanDropSeenAt.Remove(handle);
            humanDropClaimedHandles.Add(handle);
            string gunLabel = FriendlyWeaponName(weapon);
            int curRound = giftRound;
            AddTimer(0.15f, () =>
            {
                if (curRound != giftRound || !weapon.IsValid || !GiftPlayer(recipient)) return;
                if (weapon.OwnerEntity.Raw == recipient.PlayerPawn.Raw)
                {
                    if (human.IsValid) human.PrintToChat($"[人机] {recipient.PlayerName} 捡起了你发的 {gunLabel}。");
                    Logger.LogInformation("Human drop picked up: {Human} -> {Bot} ({Gun})", human.PlayerName, recipient.PlayerName, gunLabel);
                }
                else if (!weapon.OwnerEntity.IsValid && HeldPrimary(recipient) == null && botPawn.IsValid && botPawn.InBuyZone)
                {
                    PlaceForPickup(weapon, botPawn);
                }
            }, TimerFlags.STOP_ON_MAPCHANGE);
        }

        if (humanDropSeenAt.Count > seenThisTick.Count)
        {
            foreach (var stale in humanDropSeenAt.Keys.Where(k => !seenThisTick.Contains(k)).ToArray())
                humanDropSeenAt.Remove(stale);
        }
    }

    private static bool IsSecondRoundOfHalf()
    {
        var rules = GiftRules();
        if (rules == null) return false;
        int played = rules.TotalRoundsPlayed;
        int maxRounds = ConVar<int>.Find("mp_maxrounds")?.Value ?? 24;
        if (maxRounds <= 0) maxRounds = 24;
        return played==1 || (ConVar<bool>.Find("mp_halftime")?.Value??true) && played==maxRounds/2+1;
    }

    // Pro-style team economy sync: Round-2 Anti-Eco SMG/Rifle conversion, cohesive Force Buy, or disciplined Eco.
    private void ApplyTeamEconomy(List<CCSPlayerController> bots, bool isCT)
    {
        var rules=GiftRules();
        if(rules==null)return;
        var eligible=bots.Where(p=>GiftPlayer(p) && p.IsBot && !p.HasBeenControlledByPlayerThisRound &&
            p.PlayerPawn.Value!.InBuyZone && ReceiptFor(p,rules.TotalRoundsPlayed)!=null).ToList();
        if(eligible.Count==0)return;
        bots=eligible;
        string policy=budgets[eligible[0].Slot].Kind;
        // Pro Round-2 Anti-Eco conversion (pistol winner has ~$2900-$4100): full armor + helmet + MP9/MAC-10/Galil/FAMAS + utility!
        if (policy=="convert")
        {
            foreach (var bot in bots)
            {
                if (!GiftPlayer(bot) || !bot.IsBot) continue;
                var pawn = bot.PlayerPawn.Value!;
                if ((pawn.ArmorValue < 100 || !pawn.ItemServices!.As<CCSPlayer_ItemServices>().HasHelmet) && Balance(bot) >= 1000)
                    Buy(bot, "item_assaultsuit");
                if (HeldPrimary(bot) != null) continue;
                int cash = Balance(bot);
                bool preferRifle = RosterRole(bot) is "entry" or "awp";
                if (isCT)
                {
                    if (preferRifle && cash >= 2450) Buy(bot, "weapon_famas");
                    else if (cash >= 1550) Buy(bot, "weapon_mp9");
                }
                else
                {
                    if (preferRifle && cash >= 2300) Buy(bot, "weapon_galilar");
                    else if (cash >= 1350) Buy(bot, "weapon_mac10");
                }
            }
            return;
        }

        // Unified Force Buy when team avg is mid-range (or last round of half).
        if (policy is "last" or "force" or "partial")
        {
            foreach (var bot in bots)
            {
                if (!GiftPlayer(bot) || !bot.IsBot || HeldPrimary(bot) != null) continue;
                int reserve=budgets[bot.Slot].Reserve;
                int cash = Balance(bot)-reserve;
                if (bot.PlayerPawn.Value!.ArmorValue < 50 && cash >= 650)
                {
                    Buy(bot, cash >= 2200 ? "item_assaultsuit" : "item_kevlar");
                    cash = Balance(bot)-reserve;
                }
                if (isCT)
                {
                    if (cash >= 1950) Buy(bot, "weapon_famas");
                    else if (cash >= 1250) Buy(bot, "weapon_mp9");
                    else if (cash >= 700) { Swap(bot, "weapon_usp_silencer", "weapon_deagle"); Swap(bot, "weapon_hkp2000", "weapon_deagle"); }
                    else if (cash >= 500) { Swap(bot, "weapon_usp_silencer", "weapon_fiveseven"); Swap(bot, "weapon_hkp2000", "weapon_fiveseven"); }
                }
                else
                {
                    if (cash >= 1800) Buy(bot, "weapon_galilar");
                    else if (cash >= 1050) Buy(bot, "weapon_mac10");
                    else if (cash >= 700) Swap(bot, "weapon_glock", "weapon_deagle");
                    else if (cash >= 500) Swap(bot, "weapon_glock", "weapon_tec9");
                }
            }
            return;
        }

        // Disciplined Eco: keep at least $2000 for next round, upgrade pistol only with surplus.
        if (policy=="save")
        {
            foreach (var bot in bots)
            {
                if (!GiftPlayer(bot) || !bot.IsBot || HeldPrimary(bot) != null) continue;
                int cash = Balance(bot);
                if (cash >= 2700)
                {
                    if (isCT) { Swap(bot, "weapon_usp_silencer", "weapon_deagle"); Swap(bot, "weapon_hkp2000", "weapon_deagle"); }
                    else Swap(bot, "weapon_glock", "weapon_deagle");
                }
                else if (cash >= 2350)
                {
                    if (isCT) { Swap(bot, "weapon_usp_silencer", "weapon_p250"); Swap(bot, "weapon_hkp2000", "weapon_p250"); }
                    else Swap(bot, "weapon_glock", "weapon_p250");
                }
            }
        }
    }

    // Post-round pro habit: surviving bots upgrade to nearby dropped AK/M4/AWP before the next round starts.
    private void SchedulePostRoundScavenge()
    {
        int round = giftRound;
        AddTimer(1.3f, () => ScavengeNearbyUpgrades(round, 280f), TimerFlags.STOP_ON_MAPCHANGE);
        AddTimer(2.7f, () => ScavengeNearbyUpgrades(round, 360f), TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void ScavengeNearbyUpgrades(int round, float maxRange)
    {
        if (round != giftRound) return;
        var bots = Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller")
            .Where(p => GiftPlayer(p) && p.IsBot && !p.HasBeenControlledByPlayerThisRound).ToList();
        if (bots.Count == 0) return;

        var dropped = FindDroppedPrimaries(3)
            .OrderByDescending(WeaponTier)
            .ToList();
        if (dropped.Count == 0) return;

        var claimed = new HashSet<uint>();
        // Prioritize AWPers looking for a dropped AWP, then bots with lowest weapon tier.
        foreach (var bot in bots.OrderByDescending(b => RosterRole(b) == "awp" && HeldPrimary(b)?.DesignerName != "weapon_awp")
            .ThenBy(b => WeaponTier(HeldPrimary(b))))
        {
            var pawn = bot.PlayerPawn.Value!;
            var bPos = pawn.AbsOrigin!;
            var held = HeldPrimary(bot);
            int curTier = WeaponTier(held);
            bool isAwper = RosterRole(bot) == "awp";
            float range = isAwper ? maxRange + 140f : maxRange;

            var best = dropped.FirstOrDefault(w =>
            {
                if (!w.IsValid || w.OwnerEntity.IsValid || claimed.Contains(w.EntityHandle.Raw)) return false;
                int tier = WeaponTier(w);
                if (tier <= curTier) return false;
                if (w.DesignerName == "weapon_awp" && !isAwper && curTier >= 4) return false;
                var wp = w.AbsOrigin!;
                float dx = bPos.X - wp.X, dy = bPos.Y - wp.Y, dz = bPos.Z - wp.Z;
                return Math.Abs(dz) < 95f && dx * dx + dy * dy <= range * range;
            });
            if (best == null) continue;

            if (held != null)
            {
                pawn.ItemServices!.As<CCSPlayer_ItemServices>().DropActivePlayerWeapon(held);
                if (HeldPrimary(bot) != null) continue;
            }
            claimed.Add(best.EntityHandle.Raw);
            PlaceForPickup(best, pawn);
            Logger.LogInformation("Post-round scavenge: {Bot} upgraded to {Gun}", bot.PlayerName, FriendlyWeaponName(best));
        }
    }
}
