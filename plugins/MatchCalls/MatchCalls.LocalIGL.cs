using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Cvars;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private sealed class IglConfig
    {
        public bool Enabled { get; set; } = true;
        public string Endpoint { get; set; } = "http://127.0.0.1:11434/api/chat";
        public string Model { get; set; } = "qwen3:8b";
        public int TimeoutMs { get; set; } = 4000;
        public string Sides { get; set; } = "both"; // "both" | "human_team" | "bot_team"
        public bool ChatCallouts { get; set; } = true;
        public bool MidRoundCalls { get; set; } = true;
    }

    private static MatchCalls? activeInstance;
    private string iglSystemPrompt = "你是CS2职业战队顶级指挥(IGL)。只输出合法JSON，不要解释。";
    private readonly Dictionary<byte, int> iglDirectTargetSite = new();
    private readonly Dictionary<byte, float> executeUtilityUntil = new();
    private int ctThreatSite;
    private float ctThreatUntil;
    private float lastTExecuteCommitAt = -99f;

    // True once T has committed an execute or the C4 carrier is already on/entering a bombsite (never yank C4 back to T-spawn!).
    private bool IsTCommittedToSite()
    {
        if (Server.CurrentTime - lastTExecuteCommitAt < 18f) return true;
        foreach (var p in LivePlayers())
        {
            if (p.TeamNum != 2 || !CarriesC4(p)) continue;
            var pawn = p.PlayerPawn.Value;
            if (pawn?.InBombZone == true) return true;
            if (defenseA is {} sa && defenseB is {} sb)
            {
                var pos = Position(p);
                if (IsNukeMap) {if(ZoneAt(pos,pawn?.LastPlaceName) is 1 or 2)return true;}
                else if (Distance3(pos, sa) <= 820f * 820f || Distance3(pos, sb) <= 820f * 820f) return true;
            }
        }
        return false;
    }

    // Zero-coupling bridge for NadeSystem: 0=none, 1=A, 2=B
    public static int ActiveTargetSiteForTeam(int teamNum)
    {
        var inst = activeInstance;
        if (inst == null || teamNum is not (2 or 3)) return 0;
        byte side = (byte)teamNum;
        if (inst.plans.TryGetValue(side, out var p))
        {
            if (IsAttackPlan(p.Play)) return p.FinalB ? 2 : 1;
            if (p.Play is Order.StackA or Order.RetakeA) return 1;
            if (p.Play is Order.StackB or Order.RetakeB) return 2;
        }
        return inst.iglDirectTargetSite.GetValueOrDefault(side, 0);
    }

    // True during the synchronized Execute utility window (smokes + clearing mollies + entry flashes).
    public static bool IsExecuteUtilityWindow(int teamNum)
    {
        var inst = activeInstance;
        if (inst == null || teamNum is not (2 or 3)) return false;
        return inst.executeUtilityUntil.TryGetValue((byte)teamNum, out float until) && Server.CurrentTime <= until;
    }

    // Returns 1 (A) or 2 (B) when CT recently detected a threat/rush/death at that site (triggers delay smoke/molly).
    public static int ActiveThreatSiteForCt()
    {
        var inst = activeInstance;
        if (inst == null || Server.CurrentTime > inst.ctThreatUntil) return 0;
        return inst.ctThreatSite;
    }

    private void TriggerExecuteUtilityWindow(byte side, float duration = 4.5f)
    {
        executeUtilityUntil[side] = Server.CurrentTime + duration;
    }

    private void MarkCtThreatSite(bool isB, float duration = 10f)
    {
        ctThreatSite = isB ? 2 : 1;
        ctThreatUntil = Server.CurrentTime + duration;
    }

    // Strict fog-of-war round memory: each side only remembers its OWN past call + observable facts.
    private sealed record RoundMemory(
        int Round, string Winner, string PlantSite,
        string OwnPlanT, string OwnPlanCT,
        string ObservedByT, string ObservedByCT)
    {
        public Clues TRead {get;init;}
        public Clues CTRead {get;init;}
    }

    private sealed class PlanStat
    {
        public int Wins { get; set; }
        public int Losses { get; set; }
    }

    private sealed class MapMemory
    {
        public int TotalRounds { get; set; }
        public Dictionary<string, PlanStat> TPlans { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, PlanStat> CTPlans { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string,Dictionary<string,PlanStat>> ByBuy {get;set;}=new();
        public List<string> TLessons { get; set; } = new();
        public List<string> CTLessons { get; set; } = new();
    }

    private sealed class TacticsMemoryStore
    {
        public string UpdatedAt { get; set; } = "";
        public Dictionary<string, MapMemory> Maps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private IglConfig iglConfig = new();
    private DateTime iglConfigMtimeUtc;
    private TacticsMemoryStore tacticsMemory = new();
    private readonly object tacticsMemoryLock = new();
    private readonly HttpClient iglHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly List<RoundMemory> iglHistory = new();
    private readonly Dictionary<byte, string> iglLastPlan = new();
    private readonly Dictionary<byte, Order> iglPendingOrder = new();
    private readonly Dictionary<byte, (string IglName, string Callout)> iglPendingCallout = new();
    private readonly Dictionary<byte, string> iglRoundObserved = new();
    private readonly Dictionary<byte, (int Count, float NextAllowedAt)> iglMidRoundBudget = new();
    private readonly HashSet<byte> playerDirectedSides = new();
    private readonly HashSet<int> aiControlledSlots = new();
    private string iglRoundPlantSite = "none";
    private int iglEpoch;

    private void LoadIglConfig()
    {
        activeInstance = this;
        try
        {
            string rulesPath = Path.Combine(ModuleDirectory, "tactics_rules.txt");
            if (File.Exists(rulesPath))
            {
                string txt = File.ReadAllText(rulesPath, Encoding.UTF8).Trim();
                if (txt.Length > 20) iglSystemPrompt = txt;
            }
            string path = Path.Combine(ModuleDirectory, "ai_igl.json");
            if (!File.Exists(path))
            {
                var json = JsonSerializer.Serialize(iglConfig, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                });
                File.WriteAllText(path, json, new UTF8Encoding(false));
            }
            else
            {
                iglConfigMtimeUtc = File.GetLastWriteTimeUtc(path);
                var loaded = JsonSerializer.Deserialize<IglConfig>(File.ReadAllText(path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (loaded != null) iglConfig = loaded;
            }
            LoadTacticsMemory();
        }
        catch (Exception ex)
        {
            Logger.LogWarning("LocalIGL config read failed, using defaults: {Error}", ex.Message);
        }
    }

    private void ReloadIglConfigIfChanged()
    {
        try
        {
            string path = Path.Combine(ModuleDirectory, "ai_igl.json");
            if (!File.Exists(path)) return;
            var mtime = File.GetLastWriteTimeUtc(path);
            if (mtime <= iglConfigMtimeUtc) return;
            iglConfigMtimeUtc = mtime;
            var loaded = JsonSerializer.Deserialize<IglConfig>(File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (loaded != null)
            {
                iglConfig = loaded;
                modelRetry.Clear();modelFailures.Clear();
                Logger.LogInformation("LocalIGL hot-reloaded ai_igl.json enabled={Enabled} endpoint={Endpoint} model={Model}",
                    iglConfig.Enabled, iglConfig.Endpoint, iglConfig.Model);
            }
        }
        catch { }
    }

    private void LoadTacticsMemory()
    {
        try
        {
            string memPath = Path.Combine(ModuleDirectory, "tactics_memory.json");
            if (!File.Exists(memPath)) return;
            var loaded = JsonSerializer.Deserialize<TacticsMemoryStore>(File.ReadAllText(memPath, Encoding.UTF8),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (loaded != null) tacticsMemory = loaded;
        }
        catch { }
    }

    private void SaveTacticsMemoryAsync()
    {
        string memPath = Path.Combine(ModuleDirectory, "tactics_memory.json");
        string json;
        lock (tacticsMemoryLock)
        {
            tacticsMemory.UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            json = JsonSerializer.Serialize(tacticsMemory, new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            });
        }
        snapshots.Submit(memPath,Encoding.UTF8.GetBytes(json+"\n"));
    }

    private string BuildLearnedMemorySnippet(byte side)
    {
        string map = Server.MapName ?? "";
        if (string.IsNullOrEmpty(map)) return "";
        lock (tacticsMemoryLock)
        {
            if (!tacticsMemory.Maps.TryGetValue(map, out var mm) || mm.TotalRounds < 2) return "";
            var group=openingBuy.GetValueOrDefault(side);
            if(string.IsNullOrWhiteSpace(group)||!mm.ByBuy.TryGetValue(side+"-"+group,out var dict))return "";
            var ranked = dict
                .Where(kv => kv.Value.Wins + kv.Value.Losses >= 2)
                .Select(kv => new { kv.Key, Total = kv.Value.Wins + kv.Value.Losses, Rate = (double)kv.Value.Wins / (kv.Value.Wins + kv.Value.Losses) })
                .OrderByDescending(x => x.Rate).ThenByDescending(x => x.Total)
                .ToList();

            var parts = new List<string>();
            var best = ranked.Where(x => x.Rate >= 0.55).Take(2).Select(x => $"{x.Key}({(int)(x.Rate * 100)}%)").ToList();
            var weak = ranked.Where(x => x.Rate <= 0.35).Take(2).Select(x => $"{x.Key}({(int)(x.Rate * 100)}%)").ToList();
            if (best.Count > 0) parts.Add("高胜率[" + string.Join(",", best) + "]");
            if (weak.Count > 0) parts.Add("易被克[" + string.Join(",", weak) + "]");
            return parts.Count == 0 ? "" : $"地图历史统计，仅供参考，非本局敌情({map} {mm.TotalRounds}局):{string.Join(" ", parts)}。";
        }
    }

    private void MarkPlayerDirected(byte team)
    {
        StopQuery(team,"玩家接管");
        playerDirectedSides.Add(team);
        if (team == 2) playerDirectedT = true;
        iglPendingOrder.Remove(team);
        iglPendingCallout.Remove(team);
        iglMidRoundBudget[team] = (99, float.PositiveInfinity);
        // Clear AI ownership tags for this side so human owns all slots.
        foreach (var slot in aiControlledSlots.ToArray())
        {
            var p = Utilities.GetPlayerFromSlot(slot);
            if (p == null || !p.IsValid || p.TeamNum == team)
                aiControlledSlots.Remove(slot);
        }
    }

    private void ClearIglRound(bool resetHistory = false)
    {
        foreach(var key in inFlight.Keys.ToArray())StopQuery(key,"回合结束");
        iglEpoch++;
        ClearAuthority();
        ClearReadings();
        iglPendingOrder.Clear();
        iglPendingCallout.Clear();
        iglRoundObserved.Clear();
        iglMidRoundBudget.Clear();
        playerDirectedSides.Clear();
        aiControlledSlots.Clear();
        iglDirectTargetSite.Clear();
        executeUtilityUntil.Clear();
        ctThreatSite = 0;
        ctThreatUntil = 0f;
        lastTExecuteCommitAt = -99f;
        iglRoundPlantSite = "none";
        if (resetHistory)
        {
            iglHistory.Clear();
            dustRound=0;crossEvidence=new();midAsked=false;
            iglLastPlan.Clear();
            modelRetry.Clear();modelFailures.Clear();recaps.Clear();board.Clear();reportedRound=0;lastBoostRound=-99;reportDirty=false;
        }
    }

    private void RecordTeamObservation(byte side, string note)
    {
        if (string.IsNullOrWhiteSpace(note)) return;
        iglRoundObserved[side] = iglRoundObserved.TryGetValue(side, out var prev) && prev.Length < 48
            ? $"{prev},{note}" : note;
    }

    private void RecordIglPlant(int bombSite)
    {
        iglRoundPlantSite = bombSite == 1 ? "B" : "A";
    }

    private void RecordIglRoundEnd(int winnerTeam)
    {
        var rules = Rules();
        // Warmup, admin restarts and a drawn round are not losses for both teams.
        if (rules is not {WarmupPeriod:false} || winnerTeam is not (2 or 3)) return;
        int r = roundNumberAtStart>0 ? roundNumberAtStart : rules.TotalRoundsPlayed+1;
        string winner = winnerTeam == 2 ? "T" : "CT";
        string planT = openingOrder.GetValueOrDefault((byte)2, "auto");
        string planCT = openingOrder.GetValueOrDefault((byte)3, "auto");
        string obsT = iglRoundObserved.GetValueOrDefault((byte)2, "无");
        string obsCT = iglRoundObserved.GetValueOrDefault((byte)3, "无");
        if(iglHistory.Any(h=>h.Round>=r))iglHistory.RemoveAll(h=>h.Round>=r);
        iglHistory.Add(new RoundMemory(r, winner, iglRoundPlantSite, planT, planCT, obsT, obsCT) {
            TRead=clues[2], CTRead=clues[3]
        });
        if (iglHistory.Count > 5) iglHistory.RemoveAt(0);

        // Update persistent cross-match tactical self-learning memory (zero extra VRAM!)
        string map = Server.MapName ?? "";
        if (!string.IsNullOrEmpty(map) && winner is "T" or "CT")
        {
            lock (tacticsMemoryLock)
            {
                if (!tacticsMemory.Maps.TryGetValue(map, out var mm))
                {
                    mm = new MapMemory();
                    tacticsMemory.Maps[map] = mm;
                }
                mm.TotalRounds++;
                foreach(byte key in new byte[]{2,3}){
                    string plan=key==2?planT:planCT;
                    if(plan=="auto" || !openingBuy.TryGetValue(key,out var buy))continue;
                    string group=key+"-"+buy;
                    if(!mm.ByBuy.TryGetValue(group,out var stats))mm.ByBuy[group]=stats=new();
                    if(!stats.TryGetValue(plan,out var sample))stats[plan]=sample=new();
                    if(winnerTeam==key)sample.Wins++;else sample.Losses++;
                }
                if (planT != "auto")
                {
                    if (!mm.TPlans.TryGetValue(planT, out var st)) { st = new PlanStat(); mm.TPlans[planT] = st; }
                    if (winner == "T") st.Wins++; else st.Losses++;
                }
                if (planCT != "auto")
                {
                    if (!mm.CTPlans.TryGetValue(planCT, out var st)) { st = new PlanStat(); mm.CTPlans[planCT] = st; }
                    if (winner == "CT") st.Wins++; else st.Losses++;
                }
                if (obsT != "无" && !mm.TLessons.Contains(obsT))
                {
                    mm.TLessons.Add(obsT);
                    if (mm.TLessons.Count > 8) mm.TLessons.RemoveAt(0);
                }
                if (obsCT != "无" && !mm.CTLessons.Contains(obsCT))
                {
                    mm.CTLessons.Add(obsCT);
                    if (mm.CTLessons.Count > 8) mm.CTLessons.RemoveAt(0);
                }
            }
            SaveTacticsMemoryAsync();
        }
    }

    private static byte? FindHumanTeam()
    {
        foreach (var p in Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller"))
        {
            if (p.IsValid && !p.IsBot && !p.IsHLTV && p.TeamNum is 2 or 3)
                return p.TeamNum;
        }
        return null;
    }

    private int roundNumberAtStart;
    private void BeginMatchHistory()
    {
        var rules=Rules();
        roundNumberAtStart=0;
        if (rules is not { WarmupPeriod:false }) { dustRound=0;crossEvidence=new();return; }
        int played=rules.TotalRoundsPlayed;
        roundNumberAtStart=played+1;
        int regular=ConVar<int>.Find("mp_maxrounds")?.Value ?? 24;
        int overtime=ConVar<int>.Find("mp_overtime_maxrounds")?.Value ?? 6;
        bool half=(ConVar<bool>.Find("mp_halftime")?.Value ?? true) && regular>1 && played==regular/2;
        bool ot=regular>1 && played>=regular && overtime>1 && (played-regular)%(overtime/2)==0;
        if (played==0 || half || ot) iglHistory.Clear();
        StartDustRead(played,regular,half,ot,ConVar<bool>.Find("mp_halftime")?.Value??true);
    }

    private bool IglSideAllowed(byte side, byte? humanTeam)
    {
        if (iglConfig.Sides.Equals("t", StringComparison.OrdinalIgnoreCase)) return side == 2;
        if (iglConfig.Sides.Equals("ct", StringComparison.OrdinalIgnoreCase)) return side == 3;
        if (iglConfig.Sides.Equals("human_team", StringComparison.OrdinalIgnoreCase) && humanTeam != side) return false;
        if (iglConfig.Sides.Equals("bot_team", StringComparison.OrdinalIgnoreCase) && humanTeam == side) return false;
        return true;
    }

    // Ask after the first team buy pass, then reconcile against the final inventory.
    private void ScheduleIglDecisions()
    {
        ReloadIglConfigIfChanged();
        BeginReport();
        if (!iglConfig.Enabled || string.IsNullOrWhiteSpace(iglConfig.Endpoint)) return;
        if (Rules()?.WarmupPeriod!=false)return;

        int epoch = iglEpoch;
        // Team utility is purchased 3.1s after round_start. Avoid asking about an empty belt.
        int freeze = ConVar<int>.Find("mp_freezetime")?.Value ?? 15;
        float snapshotAt = Math.Clamp(freeze-.85f,.20f,3.35f);
        void RequestOpening()
        {
            if (epoch != iglEpoch || betweenRounds) return;
            var rules = Rules();
            if (rules == null || rules.WarmupPeriod || !rules.FreezePeriod) return;
            if(rules.TeamIntroPeriod){AddTimer(.30f,RequestOpening,TimerFlags.STOP_ON_MAPCHANGE);return;}
            var players = LivePlayers().ToArray();
            if (players.Length < 4) return;

            byte? humanTeam = FindHumanTeam();
            foreach (byte side in new byte[] { 2, 3 })
            {
                if (playerDirectedSides.Contains(side) || pending.ContainsKey(side) || plans.ContainsKey(side)) continue;
                if (!IglSideAllowed(side, humanTeam) || !AvailableModel(side)) continue;

                var teamPlayers = players.Where(p => p.TeamNum == side).ToArray();
                if (!teamPlayers.Any(IsAvailableBot)) continue;

                string iglName = PickIglName(teamPlayers);
                var prompt = BuildIglPrompt(side, teamPlayers, rules, midRoundReason: null);
                Ask(Stamp(side), side, iglName, prompt, false);
            }
        }
        AddTimer(snapshotAt,RequestOpening,TimerFlags.STOP_ON_MAPCHANGE);
    }

    // A delayed proposal must still match the active command, clock and player count.
    private void TryTriggerMidRoundIgl(byte side, string reason)
    {
        if(side==3 && WatchingDrop)return;
        if (!iglConfig.Enabled || !iglConfig.MidRoundCalls || string.IsNullOrWhiteSpace(iglConfig.Endpoint)) return;
        float now = Server.CurrentTime;
        if (betweenRounds || !AvailableModel(side) || inFlight.ContainsKey(side)) return;
        if (playerDirectedSides.Contains(side) || pending.ContainsKey(side)) return;
        if (plans.TryGetValue(side, out var active) && active.Caller != 0) return;
        // Never let mid-round AI yank T away once T has already committed an execute or brought C4 onto a site!
        if (side == 2 && IsTCommittedToSite()) return;

        var (usedCount, nextAllowedAt) = iglMidRoundBudget.TryGetValue(side, out var b) ? b : (0, 0f);
        // Cap at max 2 mid-round adaptations per team per round (with 11s cooldown) to prevent indecisive thrashing!
        if (usedCount >= 2 || now < nextAllowedAt) return;

        var rules = Rules();
        if (rules == null || rules.WarmupPeriod || rules.FreezePeriod || rules.BombPlanted) return;
        float elapsed = now - openingAt;
        if (elapsed < 8f || elapsed > 95f) return;

        var players = LivePlayers().ToArray();
        byte? humanTeam = FindHumanTeam();
        if (!IglSideAllowed(side, humanTeam)) return;

        var teamPlayers = players.Where(p => p.TeamNum == side).ToArray();
        if (!teamPlayers.Any(IsAvailableBot)) return;

        string iglName = PickIglName(teamPlayers);
        var prompt = BuildIglPrompt(side, teamPlayers, rules, midRoundReason: reason);
        // Skip a redundant inference when the only permitted answer is to stay.
        if(prompt.Choices.Length<2)return;
        iglMidRoundBudget[side] = (usedCount + 1, now + 11f);
        Ask(Stamp(side), side, iglName, prompt, true);
    }

    private string PickIglName(CCSPlayerController[] teamPlayers)
    {
        var bots = teamPlayers.Where(IsAvailableBot).ToArray();
        var igl = bots.FirstOrDefault(b => RosterFor(b.Slot)?.Detail(b.Slot)?.Contains("指挥") == true)
               ?? bots.FirstOrDefault(b => ProRole(b.Slot) == "support")
               ?? bots.FirstOrDefault();
        return igl==null?"IGL":ReportName(igl);
    }

    private string BuildRosterSummary(CCSPlayerController[] teamPlayers)
    {
        string clan = teamPlayers.Select(p => p.Clan?.Trim()).FirstOrDefault(c => !string.IsNullOrEmpty(c)) ?? "Team";
        var parts = teamPlayers.Select(p =>
        {
            string role = p.IsBot ? (ProRole(p.Slot) ?? "rifle") : "player";
            return $"{ReportName(p)}({role})";
        });
        return $"{clan}: {string.Join(",", parts)}";
    }

    private static (int ScoreT, int ScoreCT) ReadScores()
    {
        int t = 0, ct = 0;
        foreach (var tm in Utilities.FindAllEntitiesByDesignerName<CCSTeam>("cs_team_manager"))
        {
            if (!tm.IsValid) continue;
            if (tm.TeamNum == 2) t = tm.Score;
            else if (tm.TeamNum == 3) ct = tm.Score;
        }
        return (t, ct);
    }

    private (string Awpers, int Smokes, int Flashes, int Fires, int Hes) SummarizeEquipment(CCSPlayerController[] teamPlayers)
    {
        var awpers = new List<string>();
        int sm = 0, fl = 0, fi = 0, he = 0;
        foreach (var p in teamPlayers)
        {
            var ws = p.PlayerPawn.Value?.WeaponServices;
            if (ws == null) continue;
            int flashes=0;
            foreach (var h in ws.MyWeapons)
            {
                var w = h.Value;
                if (w == null || !w.IsValid) continue;
                string name = w.DesignerName;
                if (name == "weapon_awp") awpers.Add(ReportName(p));
                else if (name == "weapon_smokegrenade") sm++;
                else if (name == "weapon_flashbang") {
                    var data=w.As<CCSWeaponBase>().VData;
                    int idx=data?.PrimaryAmmoType??-1;
                    flashes=Math.Max(flashes,(uint)idx<ws.Ammo.Length ? (int)ws.Ammo[idx] : 1);
                }
                else if (name is "weapon_molotov" or "weapon_incgrenade") fi++;
                else if (name == "weapon_hegrenade") he++;
            }
            fl+=flashes;
        }
        return (awpers.Count == 0 ? "无" : string.Join(",", awpers), sm, fl, fi, he);
    }

    private string EstimateStreakAndEnemyEco(byte side)
    {
        if (iglHistory.Count == 0) {
            int played=Rules()?.TotalRoundsPlayed??0;
            int regular=ConVar<int>.Find("mp_maxrounds")?.Value??24;
            if(played==0 || regular>1 && played==regular/2 && (ConVar<bool>.Find("mp_halftime")?.Value??true))
                return "半场首局(手枪局)";
            return "没有本半场有效战绩，对手装备未知";
        }
        string ownTag = side == 2 ? "T" : "CT";
        int streak = 0;
        bool winning = iglHistory[^1].Winner == ownTag;
        for (int i = iglHistory.Count - 1; i >= 0; i--)
        {
            if (iglHistory[i].Winner == "Draw") break;
            if ((iglHistory[i].Winner == ownTag) == winning) streak++;
            else break;
        }
        string result=winning?"胜":"负";
        string read=side==3 && dustRound>0 ? ReadLabel(midRead)+"（推测）" : "对手当前装备未知";
        return streak==1 ? $"上局我方{result}，{read}" : $"我方{streak}连{result}，{read}";
    }

    private readonly record struct Brief(string Text,string[] Choices);
    private Brief BuildIglPrompt(byte side, CCSPlayerController[] teamPlayers, CCSGameRules rules, string? midRoundReason)
    {
        bool isT = side == 2;
        int avgCash = (int)teamPlayers.Average(p => p.InGameMoneyServices?.Account ?? 0);
        int rifles = teamPlayers.Count(HasPrimary);
        int roundNum = rules.TotalRoundsPlayed + 1;
        string roster = BuildRosterSummary(teamPlayers);
        var (scoreT, scoreCT) = ReadScores();
        var (awpers, sm, fl, fi, he) = SummarizeEquipment(teamPlayers);
        string momentum = EstimateStreakAndEnemyEco(side);
        string lesson = TeamLesson(side,iglHistory.ToArray());

        // STRICT FOG-OF-WAR: only include OWN team's past plan + observable facts (never opponent's secret plan!).
        string recentText = iglHistory.Count == 0
            ? "首局"
            : string.Join("; ", iglHistory.TakeLast(4).Select(h =>
                isT
                    ? $"R{h.Round}:{h.Winner}胜,下包{h.PlantSite},我方用{h.OwnPlanT},我方见闻:{h.ObservedByT}"
                    : $"R{h.Round}:{h.Winner}胜,下包{h.PlantSite},我方用{h.OwnPlanCT},我方目击:{h.ObservedByCT}"));

        if (midRoundReason != null)
        {
            var allLive = LivePlayers().ToArray();
            int aliveT = allLive.Count(p => p.TeamNum == 2);
            int aliveCT = allLive.Count(p => p.TeamNum == 3);
            int remSec = Math.Max(0, (int)(rules.RoundStartTime + rules.RoundTime - Server.CurrentTime));
            bool allowSave = remSec <= 35 && (isT ? aliveCT - aliveT >= 2 : aliveT - aliveCT >= 2);
            string midAllowed=MidChoices(side,rules,allLive,allowSave && EconomyContinues(rules,side));
            string curPlan = iglLastPlan.GetValueOrDefault(side, "auto");
            string item=isT ? reserve is {Stored:>0,Collect:false} ? "后场已存包，确认执行后会指定一人回收，预留取包时间。":
                reserve is {Collect:true} ? "正回收存包。":droppedC4FetcherSlot>=0?"正接应意外掉包。":"" : "";
            if(isT && climb!=null)item+="两名队员正在双架上山。";
            return new Brief($"CS2局中临场变阵。地图:{Server.MapName}, 比分T{scoreT}:CT{scoreCT}(第{roundNum}局), 阵营:{(isT ? "T进攻" : "CT防守")}, " +
                   $"剩余时间:{remSec}秒, 存活人数:T{aliveT}vCT{aliveCT}, 存活阵容:[{roster}], AWP:{awpers}, 剩余道具:烟{sm}/闪{fl}/火{fi}/雷{he}, " +
                   $"原战术:{curPlan}。{item}刚发生:[{midRoundReason}]。我方最新报点[{CurrentIntel(side)}]，声音不等于见人，旧情报不保证位置。{lesson}" +
                   $"同方向表示维持，Go 表示提前合点。请从[{midAllowed}]选1个最合理的临场指令，严格输出JSON:" +
                   "{\"plan\":\"指令名\"}",midAllowed.Split(','));
        }

        var facts=ReadOpening(side,teamPlayers,rules);
        openingBuy[side]=facts.Buy;
        var available=OpeningChoices(facts);
        string allowed=string.Join(",",Shortlist(available).Select(o=>o.Play));
        string learned = BuildLearnedMemorySnippet(side);
        return new Brief($"CS2职业战队开局指挥。地图:{Server.MapName}, 比分T{scoreT}:CT{scoreCT}(第{roundNum}局), 阵营:{(isT ? "T进攻" : "CT防守")}, " +
               $"势头:{momentum}, 我方阵容:[{roster}], 本队均钱:${avgCash}, 长枪:{rifles}/{teamPlayers.Length}, AWP:{awpers}, 道具:烟{sm}/闪{fl}/火{fi}/雷{he}, " +
               $"仅限我方视角近期记录:[{recentText}]。{lesson}{learned}" +
               $"下列候选已按购买与近期路线筛选。只从[{allowed}]选一个，先考虑上局暴露的弱点，仅输出JSON" +
               "{\"plan\":\"战术名\"}",allowed.Split(','));
    }

    private static bool TryParseIglOrder(byte side, string? name, bool isMidRound, out Order order)
    {
        order = Order.Release;
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (!Enum.TryParse<Order>(name.Trim(), true, out var parsed) ||
            !string.Equals(parsed.ToString(),name.Trim(),StringComparison.OrdinalIgnoreCase))return false;
        bool valid = side == 2
            ? (isMidRound ? parsed is Order.A or Order.B or Order.Go or Order.Save : (IsAttackPlan(parsed) || parsed is Order.A or Order.B))
            : (isMidRound ? parsed is Order.Elastic or Order.StackA or Order.StackB or Order.Save : IsDefensePlan(parsed));
        if (!valid) return false;
        if (IsRoute(parsed) && MapRoutes() == null)
            parsed = parsed == Order.RouteB ? Order.B : Order.A;
        order = parsed;
        return true;
    }

    private static void BroadcastTeamIglChat(byte side, string iglName, string callout)
    {
        foreach (var p in Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller"))
        {
            if (p.IsValid && !p.IsBot && !p.IsHLTV && p.TeamNum == side)
                p.PrintToChat($"[AI指挥 · {iglName}] {callout}");
        }
    }

    private void ExecutePendingIglOrders()
    {
        releasingOrders=true;
        try {CollectReplies();}finally {releasingOrders=false;}
        foreach(byte key in inFlight.Keys.ToArray()) StopQuery(key,"已到开局时间");
        PlanOnRelease();
    }

    private void ApplyAiIglOrder(byte side, Order order, string iglName, string callout, bool printChat = true, bool isMidRound = false)
    {
        var nav = Nav();
        if (nav == null) return;

        // Guard premature AI Save: pros only call pre-plant Save with <= 35s left and down >= 2 players.
        if (order == Order.Save)
        {
            var rules = Rules();
            var live = LivePlayers().ToArray();
            int friends = live.Count(p => p.TeamNum == side);
            int enemies = live.Count(p => p.TeamNum == (side == 2 ? 3 : 2));
            float rem = rules != null ? rules.RoundStartTime + rules.RoundTime - Server.CurrentTime : 99f;
            if (rules==null || rules.BombPlanted || rem > 35f || enemies - friends < 2 ||
                !EconomyContinues(rules,side) || side==2 && (Arming() || IsTCommittedToSite())) return;
        }

        // Never let T mid-round AI abort an active site execute / bomb plant!
        if (isMidRound && side == 2 && order is Order.A or Order.B && IsTCommittedToSite())
            return;

        if(order==Order.Go && !plans.ContainsKey(side))return;
        void Announce() {
            if (printChat && iglConfig.ChatCallouts) BroadcastTeamIglChat(side,iglName,callout);
        }

        if (order == Order.Go)
        {
            if (plans.TryGetValue(side, out var p) && p.Caller == 0)
            {
                if (p.Phase == 1) FinishTrailers(p, nav);
                else Commit(p, nav, "AI指挥提前提速");
                Announce();
            }
            return;
        }
        if (order == Order.Save)
        {
            NewCall(side,"AI/Save");
            plans.Remove(side);
            ReleaseSide(side);
            var bomb = LiveBomb();
            Point? hazard = bomb == null ? null : Point.At(bomb.AbsOrigin!);
            var bots = Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller")
                .Where(p => IsAvailableBot(p) && p.TeamNum == side).ToArray();
            int saved = bots.Count(b => BeginSave(b, "ai-igl", hazard, false));
            if(saved>0) Announce();
            Logger.LogInformation("LocalIGL applied Save team={Team} bots={Count}", side, saved);
            return;
        }
        // CRITICAL: On CT mid-round, NEVER call StartAiTeamPlan (which runs ReleaseSide(3) and cancels active C4/rush rotations!!).
        if (isMidRound && side == 3)
        {
            if (order is Order.StackA or Order.StackB) {
                int v=callVersion[side];
                TriggerCtEarlyRotate(order == Order.StackB, "ai-igl");
                if(v!=callVersion[side]) Announce();
            }
            return;
        }
        if (IsAttackPlan(order) || IsDefensePlan(order))
        {
            // Keep Caller=0 for AI-initiated plans so auto-save knows it can safely supersede AI retake.
            StartAiTeamPlan(side, null, order, nav);
            if (plans.TryGetValue(side,out var accepted) && accepted.Play==order) Announce();
        }
        else if (order is Order.A or Order.B)
        {
            var (a, b) = Sites();
            int target = order == Order.A ? a : b;
            if (target < 0) return;
            var bots = Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller")
                .Where(p => IsAvailableBot(p) && p.TeamNum == side).ToArray();
            if (bots.Length == 0) return;
            plans.Remove(side);
            ReleaseSide(side);
            if (side == 2)
            {
                DispatchStaggeredTExecute(bots.Select(x => x.Slot).ToArray(), target, order == Order.B, aiOwned: true);
                RecordAccepted(side,order,!isMidRound);
                Announce();
                Logger.LogInformation("LocalIGL applied staggered T execute order={Order} bots={Count}", order, bots.Length);
                return;
            }
            iglDirectTargetSite[side] = order == Order.A ? 1 : 2;
            int moved = 0;
            foreach (var bot in bots)
            {
                bool toB = order == Order.B;
                if (MoveBotToSiteSafely(bot, nav, target, toB, aiOwned: true) && nav.IsControlled(bot.Slot))
                {
                    if (!safeRotates.ContainsKey(bot.Slot))
                        assigned[bot.Slot] = (side, bot.PlayerPawn.Raw, target == a ? 1 : 2);
                    aiControlledSlots.Add(bot.Slot);
                    moved++;
                }
            }
            Logger.LogInformation("LocalIGL applied direct team={Team} order={Order} bots={Count}", side, order, moved);
        }
    }
}
