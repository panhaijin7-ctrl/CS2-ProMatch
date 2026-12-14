using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Events;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.UserMessages;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace NadeSystem;

public partial class NadeSystemPlugin : BasePlugin
{
    // ═══════════════════════════════════════════════════════════
    //  Load
    // ═══════════════════════════════════════════════════════════

    // * Initializes data, event handlers, listeners, and commands
    public override void Load(bool hotReload)
    {
        ReadInventoryRules();
        LoadUtilityShop();
        RegisterMatchThrows();
        RegisterAntiFlash();
        if (ConVar<int>.Find("game_type")?.Value == 0) {
            Server.ExecuteCommand("exec local_bot_utility.cfg");
            AddTimer(0.2f, () => {
                string Weight(string kind) {
                    var cvar=ConVar.Find($"sv_bot_buy_{kind}_weight");
                    return cvar?.Type switch {
                        ConVarType.Int32 => cvar.GetPrimitiveValue<int>().ToString(),
                        ConVarType.Float32 => cvar.GetPrimitiveValue<float>().ToString(),
                        _ => cvar?.Type.ToString() ?? "missing"
                    };
                }
                Logger.LogInformation("Competitive grenade buy weights: smoke={Smoke} flash={Flash} fire={Fire} he={HE} decoy={Decoy}",
                    Weight("smoke"),Weight("flash"),Weight("molotov"),Weight("hegrenade"),Weight("decoy"));
            });
        }
        Directory.CreateDirectory(DataDir);
        LoadDb();

        RegisterEventHandler<EventRoundStart>(OnRoundStart);
        RegisterEventHandler<EventRoundFreezeEnd>(OnFreezeEnd);
        RegisterEventHandler<EventRoundEnd>(OnRoundEnd);
        RegisterEventHandler<EventGrenadeThrown>(OnGrenadeThrown);
        RegisterEventHandler<EventPlayerDeath>(OnPlayerDeath);
        RegisterListener<Listeners.OnTick>(OnTick);
        RegisterEventHandler<EventBombBegindefuse>(OnBombBeginDefuse);
        RegisterEventHandler<EventBombBeginplant>(OnBombBeginPlant);
        RegisterEventHandler<EventPlayerHurt>(OnPlayerHurt);
        RegisterEventHandler<EventPlayerBlind>(OnPlayerBlind);
        RegisterEventHandler<EventWeaponFire>(OnWeaponFire);
        RegisterEventHandler<EventPlayerSound>(OnPlayerSound);
        RegisterListener<Listeners.OnMapStart>(_ =>
        {
            _observedRound = 0;
            _db.Clear();
            LoadDb();
            _cooldowns.Clear();
            _roundCountByTeam.Clear();
            _replayBots.Clear();
            _roundNadeMoneyPerBot.Clear();
        });

        AddCommand("bot_nades", "Control bots' nade throw mode (off/less/normal/more/max)", CmdBotNades);

        Server.PrintToConsole($"[NadeSystem] Loaded — {_db.Count} grenades in DB.");
    }


    // * Resets all per-round plugin state when a round starts
    private HookResult OnRoundStart(EventRoundStart @event, GameEventInfo info)
    {
        bool previousMode=_competitiveMatch;
        ReadInventoryRules();
        if (previousMode!=_competitiveMatch) IndexCurrentMap();
        var rules = Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault()?.GameRules;
        _observedRound = _competitiveMatch && rules != null && !rules.WarmupPeriod ? rules.TotalRoundsPlayed + 1 : 0;
        _tThrows = new RoundCounter();
        _ctThrows = new RoundCounter();
        _roundOver  = false;
        _freezeEndTime = 0f;
        _roundCountByTeam.Clear();
        _roundCountByBot.Clear();
        _cooldowns.Clear();
        _replayBots.Clear();
        _smokeCooldownBots.Clear();
        _roundSpendPerBot.Clear();
        _roundNadeMoneyPerBot.Clear();
        _defuseSmokeUsed  = false;
        _defuseFlashUsed  = false;
        _plantSmokeUsed   = false;
        _botMolotovDmgStart.Clear();
        _earlySmokeCountByTeam.Clear();
        _botInFlashZone.Clear();
        _botFlashRatioWindow.Clear();
        _botFlashImmunityUntil.Clear();
        _molotovEscapeSmokeCooldown.Clear();
        _retaliationCooldown.Clear();
        // Information System
        _playerSounds.Clear();
        _botLastFireTime.Clear();
        _botLastHurtTime.Clear();
        ResetProUtilityRoundState();
        foreach (var key in _probFailCooldown.Where(kv => kv.Value <= Server.CurrentTime).Select(kv => kv.Key).ToList())
            _probFailCooldown.Remove(key);
        // Save money for poor bots
        _poorBots.Clear();
        if (!IsPistolRound())
        {
            foreach (var bot in Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller"))
            {
                if (!bot.IsValid || !bot.IsBot) continue;
                // Mark bots with < 2800 as poor
                if (bot.InGameMoneyServices?.Account < 2800)
                    _poorBots.Add((uint)bot.Index);
            }
        }
        BeginBudget();
        int pass=purchaseEpoch;
        // round_start may precede the actual shop by the whole team cinematic.
        void OpenShop() {
            if(_roundOver || pass!=purchaseEpoch || _freezeEndTime!=0 || rules?.FreezePeriod!=true || rules.WarmupPeriod)return;
            if(rules.TeamIntroPeriod){AddTimer(.25f,OpenShop,TimerFlags.STOP_ON_MAPCHANGE);return;}
            BuyTeamUtility();
        }
        AddTimer(3.1f,OpenShop,TimerFlags.STOP_ON_MAPCHANGE);
        return HookResult.Continue;
    }

    // * Records the time when the freeze period ends
    private HookResult OnFreezeEnd(EventRoundFreezeEnd @event, GameEventInfo info)
    {
        BuyTeamUtility();
        _freezeEndTime = Server.CurrentTime;
        _roundNadeMoneyPerBot.Clear();
        foreach (var bot in Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller"))
        {
            if (!bot.IsValid || !bot.IsBot) continue;
            var money = bot.InGameMoneyServices;
            if (money == null) continue;
            _roundNadeMoneyPerBot[(uint)bot.Index] = Math.Max(0, money.Account);
        }
        return HookResult.Continue;
    }

    // * Checks whether a bot still has enough freeze-end money for a grenade
    private bool HasLockedNadeMoney(uint botIdx, int cost)
        => _roundNadeMoneyPerBot.TryGetValue(botIdx, out int availableMoney)
            && availableMoney >= cost;

    // * Charges a grenade against the bot's freeze-end money allowance
    private void SpendLockedNadeMoney(uint botIdx, int cost)
    {
        if (!_roundNadeMoneyPerBot.TryGetValue(botIdx, out int availableMoney)) return;
        _roundNadeMoneyPerBot[botIdx] = Math.Max(0, availableMoney - cost);
    }

    private int _observedRound;
    private RoundCounter _tThrows = new();
    private RoundCounter _ctThrows = new();

    private HookResult OnGrenadeThrown(EventGrenadeThrown evt, GameEventInfo info)
    {
        if (_observedRound == 0 || _roundOver) return HookResult.Continue;
        var player = evt.Userid;
        if (player == null || !player.IsValid || !player.IsBot || player.TeamNum is not (2 or 3)) return HookResult.Continue;
        var counter = player.TeamNum == 2 ? _tThrows : _ctThrows;
        var item = evt.Weapon;
        if (item.StartsWith("weapon_", StringComparison.Ordinal)) item = item.Substring(7);
        switch (item)
        {
            case "flashbang": counter.Flash++; break;
            case "smokegrenade": counter.Smoke++; break;
            case "hegrenade": counter.HE++; break;
            case "molotov":
            case "incgrenade": counter.Molotov++; break;
            case "decoy": counter.Decoy++; break;
        }
        return HookResult.Continue;
    }

    private static string SummarizeThrows(RoundCounter counter)
        => $"smoke={counter.Smoke} flash={counter.Flash} fire={counter.Molotov} he={counter.HE} decoy={counter.Decoy}";

    // * Stops grenade processing after the round ends
    private HookResult OnRoundEnd(EventRoundEnd @event, GameEventInfo info)
    {
        _roundOver = true;
        if (_observedRound > 0)
        {
            Logger.LogInformation("Bot grenade throws map={Map} round={Round} T[{T}] CT[{CT}]",
                Server.MapName, _observedRound, SummarizeThrows(_tThrows), SummarizeThrows(_ctThrows));
            _observedRound = 0;
        }
        return HookResult.Continue;
    }

    // A dead player makes no more sound, so drop their event state immediately
    // * Removes sound information retained for a dead player
    private HookResult OnPlayerDeath(EventPlayerDeath @event, GameEventInfo info)
    {
        var player = @event.Userid;
        if (player != null && player.IsValid)
            _playerSounds.Remove((uint)player.Index);
        return HookResult.Continue;
    }

    // * Determines whether the current round is a pistol round
    private bool IsPistolRound()
    {
        try
        {
            var gameRules = Utilities
                .FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules")
                .FirstOrDefault()?.GameRules;
            if (gameRules == null) return false;

            int played    = gameRules.TotalRoundsPlayed;
            int maxRounds = ConVar.Find("mp_maxrounds")?.GetPrimitiveValue<int>() ?? 24;
            if (maxRounds   <= 0) maxRounds   = 24;

            int half   = maxRounds / 2;

            return played == 0
                || (played == half && (ConVar<bool>.Find("mp_halftime")?.Value??true));
        }
        catch { return false; }
    }

    // * Calculates the grenade spending cap for the current round
    private int GetRoundSpendCap(bool isCT, bool isPoor)
    {
        if (IsPistolRound()) return 800;
        // Poor bots get a lower spend cap
        if (isPoor) return 500;

        var costTable = isCT ? CostCT : CostT;
        int cap = costTable["flash"]
                + costTable["smoke"]
                + costTable["he"]
                + costTable["molotov"];
        return cap;
    }
    // Don't blind ourselves and our teammates
    // * Cancels friendly flashes covered by temporary bot immunity
    private HookResult OnPlayerBlind(EventPlayerBlind @event, GameEventInfo info)
    {
        if (_competitiveMatch) return HookResult.Continue;
        var victim   = @event.Userid;

        if (victim is null || !victim.IsValid || !victim.IsBot)
            return HookResult.Continue;
        // In case the bot has been taken over
        bool isTakenOver = victim.HasBeenControlledByPlayerThisRound;
        if (isTakenOver)
            return HookResult.Continue;

        var pawn = victim.PlayerPawn?.Value;
        if (_botFlashImmunityUntil.TryGetValue((uint)victim.Index, out float immuneUntil)
            && Server.CurrentTime <= immuneUntil)
        {
            if (pawn != null && pawn.IsValid)
            {
                @event.BlindDuration = 0f;

                ref float blindStartTime = ref pawn.BlindStartTime;
                blindStartTime = 0f;

                ref float blindUntilTime = ref pawn.BlindUntilTime;
                blindUntilTime = 0f;

                ref float flashDuration = ref pawn.FlashDuration;
                flashDuration = 0f;

                ref float flashMaxAlpha = ref pawn.FlashMaxAlpha;
                flashMaxAlpha = 0f;
            }
        }
        return HookResult.Continue;
    }
    // ═══════════════════════════════════════════════════════════
    //  Tick
    // ═══════════════════════════════════════════════════════════

    // * Schedules periodic information, zone, and cooldown maintenance
    private void OnTick()
    {
        if (!motionWorldActive) return;
        _tick++;
        if (_botNadesMode == "off")
        {
            if (_tick % 256 == 0) PruneCooldowns();
            return;
        }
        if (_tick % 4   == 0) CheckBotZones();
        if (_tick % 256 == 0) PruneCooldowns();
    }
}
