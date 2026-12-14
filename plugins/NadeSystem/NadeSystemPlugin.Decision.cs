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

namespace NadeSystem;

public partial class NadeSystemPlugin : BasePlugin
{
    // ═══════════════════════════════════════════════════════════
    //  Normal mode/ more mode decision system
    // ═══════════════════════════════════════════════════════════

    // * Runs situational checks before attempting a replay
    private bool TryConditionalReplay(CCSPlayerController bot, GrenadeData g,
        List<CCSPlayerController> allControllers, FlashTargetEvaluation? flashEvaluation = null,
        float? flashRatio = null)
    {
        var pawn = bot.PlayerPawn?.Value;
        if (pawn == null || !pawn.IsValid) return false;
        if (_competitiveMatch && ReadOrder(bot.TeamNum,bot.Slot)<0)return false;
        // This is a deferral, not a failed probability roll. In particular it
        // must not create a cooldown that outlives the start of the execute.
        if(_competitiveMatch && _matchInventory && bot.TeamNum==2 && g.GrenadeType=="smoke" &&
           (_botNadesMode is "normal" or "less") && KeepLastSmoke(bot,allControllers))return false;
        if (!PassesSituationalCheck(bot, pawn, g, g.GrenadeType, allControllers, flashEvaluation))
        {
            // Probability attempt cooldown
            if (g.GrenadeType.Equals("smoke", StringComparison.OrdinalIgnoreCase))
            {
                _smokeCooldownBots.Add((uint)bot.Index);
                AddTimer(1f, () => _smokeCooldownBots.Remove((uint)bot.Index));
            }
            return false;
        }
        return TryReplay(bot, g, allControllers, flashRatio);
    }

    // Do not spend the last bot-owned team smoke on an automatic map-control
    // replay while the main group is still waiting for its call. A canceled
    // action immediately returns its item to the pool. Human inventory never counts.
    private const float FirstSmokeWindow=6f;
    private bool tracedReserve;
    private bool KeepLastSmoke(CCSPlayerController actor,List<CCSPlayerController> players) {
        if(HeldGrenade(actor,"smoke")==null)return false;
        bool shared=(_roundCountByTeam.TryGetValue(2,out var released) && released.Smoke>0) ||
            PendingLineups(2,"smoke")>0;
        if(!shared)return false;
        var plan=Brief(actor.Slot);
        if(plan.Phase!=1 || plan.Site is not (1 or 2))return false;
        int alive=0;
        foreach(var p in players) {
            if(!p.IsValid || p.TeamNum!=2 || !p.PawnIsAlive)continue;
            alive++;
            if(p.Slot==actor.Slot || !p.IsBot || p.HasBeenControlledByPlayerThisRound)continue;
            if(motions.TryGetValue(p.Slot,out var casting) && casting.Lineup?.GrenadeType=="smoke")continue;
            if(HeldGrenade(p,"smoke")!=null)return false;
        }
        if(alive<3)return false;
        if(traceMotions && !tracedReserve) {
            tracedReserve=true;
            Server.PrintToConsole($"[SupplyQA] preserve tick={Server.TickCount} slot={actor.Slot} phase={plan.Phase} site={plan.Site}");
        }
        return true;
    }
    private Func<int,int,float,float,float,bool,int>? _supportOffer;
    private Func<int,int,bool>? _supportUpdate;
    private Func<int, int, int>? _orderVersion;
    private Func<bool>? _authorityActive, _heardDefuse;
    private Func<int,uint,(int Kind,float X,float Y,float Z)>? _contact;
    private (int Kind,float X,float Y,float Z) Report(int team,CCSPlayerController target)
    {
        EnsureMatchCallsBridge();
        return _contact?.Invoke(team,target.PlayerPawn.Raw) ?? default;
    }
    private bool RecentDefuseCue()
    {
        EnsureMatchCallsBridge();
        return _heardDefuse?.Invoke()==true;
    }
    private int ReadOrder(int side,int slot)
    {
        EnsureMatchCallsBridge();
        return _orderVersion?.Invoke(side,slot) ?? 0;
    }
    private Func<int,float,float,float,bool>? _blocksOwnRoute;
    private bool WouldBlockRoute(int side,Vec3 landing) {
        EnsureMatchCallsBridge();
        return _blocksOwnRoute?.Invoke(side,landing.X,landing.Y,landing.Z)==true;
    }
    private Func<float,float,float,int>? _siteForPoint;
    private Func<int, int>? _matchCallsTargetSite;
    private Func<int, bool>? _matchCallsExecWindow;
    private Func<int>? _matchCallsCtThreatSite;
    private float _nextMatchCallsLookup = -1f;
    private readonly Dictionary<(int Team, string Kind), int> _earlyDamageByTeam = new();
    private bool _executeMollyUsedT;

    private void ResetProUtilityRoundState()
    {
        _reservedLandings.Clear(); _retryFlash.Clear();tracedReserve=false;
        _earlyDamageByTeam.Clear();
        _executeMollyUsedT = false;
        dust2CrossHeReleased = false;
        _midDone=false; _midSlot=-1; _settle=0;
    }

    private void EnsureMatchCallsBridge()
    {
        float now = Server.CurrentTime;
        if(_authorityActive?.Invoke()==false) {
            _matchCallsTargetSite=null; _matchCallsExecWindow=null; _matchCallsCtThreatSite=null;
            _prepareMid=null; _preferMid=null; _askMid=null; _readyMid=null; _updateMid=null;
            _utilityBrief=null; _blocksOwnRoute=null; _offerScreen=null; _screenUpdate=null;
            _siteForPoint=null; _supportOffer=null; _supportUpdate=null; _contact=null; _heardDefuse=null; _orderVersion=null; _authorityActive=null; _nextMatchCallsLookup=-1;
        }
        if (_matchCallsTargetSite != null || (now < _nextMatchCallsLookup && _nextMatchCallsLookup - now <= 5f)) return;
        _nextMatchCallsLookup = now + 3f;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies().Reverse())
        {
            if (asm.GetName().Name != "MatchCalls") continue;
            var t = asm.GetType("MatchCalls");
            if (t == null) continue;
            var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public;
            var live=t.GetMethod("HasMatchAuthority",flags)?.CreateDelegate<Func<bool>>();
            if(live==null || !live())continue;
            _authorityActive=live;
            _preferMid=t.GetMethod("WantsMidCover",flags)?.CreateDelegate<Func<int,bool>>();
            _askMid=t.GetMethod("PlanMidCover",flags)?.CreateDelegate<Func<int,int[],int>>();
            _prepareMid=t.GetMethod("MidCoverPrepare",flags)?.CreateDelegate<Func<int,bool>>();
            _readyMid=t.GetMethod("MidCoverReady",flags)?.CreateDelegate<Func<int,bool>>();
            _updateMid=t.GetMethod("MidCoverUpdate",flags)?.CreateDelegate<Action<int,int>>();
            _utilityBrief=t.GetMethod("UtilityBrief",flags)?.CreateDelegate<Func<int,(int,int,int,int)>>();
            _blocksOwnRoute=t.GetMethod("BlocksOwnRoute",flags)?.CreateDelegate<Func<int,float,float,float,bool>>();
            _offerScreen=t.GetMethod("OfferScreen",flags)?.CreateDelegate<Func<int,float,float,float,int>>();
            _screenUpdate=t.GetMethod("ScreenUpdate",flags)?.CreateDelegate<Action<int,int>>();
            _siteForPoint=t.GetMethod("SiteAtLanding",flags)?.CreateDelegate<Func<float,float,float,int>>();
            _supportOffer=t.GetMethod("SupportOffer",flags)?.CreateDelegate<Func<int,int,float,float,float,bool,int>>();
            _supportUpdate=t.GetMethod("SupportUpdate",flags)?.CreateDelegate<Func<int,int,bool>>();
            _contact=t.GetMethod("KnownContact",flags)?.CreateDelegate<Func<int,uint,(int,float,float,float)>>();
            _heardDefuse=t.GetMethod("HeardDefuse",flags)?.CreateDelegate<Func<bool>>();
            _orderVersion=t.GetMethod("UtilityOrder",flags)?.CreateDelegate<Func<int,int,int>>();
            _matchCallsTargetSite = t.GetMethod("ActiveTargetSiteForTeam", flags)?.CreateDelegate<Func<int, int>>();
            _matchCallsExecWindow = t.GetMethod("IsExecuteUtilityWindow", flags)?.CreateDelegate<Func<int, bool>>();
            _matchCallsCtThreatSite = t.GetMethod("ActiveThreatSiteForCt", flags)?.CreateDelegate<Func<int>>();
            if (_matchCallsTargetSite != null) break;
        }
    }

    // Queries MatchCalls.ActiveTargetSiteForTeam(teamNum): 0=none, 1=A, 2=B.
    private int GetTeamExecuteSite(int teamNum)
    {
        EnsureMatchCallsBridge();
        try { return _matchCallsTargetSite?.Invoke(teamNum) ?? 0; }
        catch { _matchCallsTargetSite = null; return 0; }
    }

    private bool IsInExecuteWindow(int teamNum)
    {
        EnsureMatchCallsBridge();
        try { return _matchCallsExecWindow?.Invoke(teamNum) ?? false; }
        catch { _matchCallsExecWindow = null; return false; }
    }

    private int GetCtThreatSite()
    {
        EnsureMatchCallsBridge();
        try { return _matchCallsCtThreatSite?.Invoke() ?? 0; }
        catch { _matchCallsCtThreatSite = null; return 0; }
    }

    // Returns 1 if landing is closer to Site A, 2 if closer to Site B, 0 if unknown.
    private int NearestSiteForLanding(Vec3 landing)
    {
        if(_competitiveMatch && Server.MapName=="de_nuke") {
            EnsureMatchCallsBridge();
            return _siteForPoint?.Invoke(landing.X,landing.Y,landing.Z)??0;
        }
        var res = Utilities.FindAllEntitiesByDesignerName<CCSPlayerResource>("cs_player_manager").FirstOrDefault();
        if (res == null || !res.IsValid) return 0;
        var a = res.BombsiteCenterA;
        var b = res.BombsiteCenterB;
        float da = Dist3D(landing.X, landing.Y, landing.Z, a.X, a.Y, a.Z);
        float db = Dist3D(landing.X, landing.Y, landing.Z, b.X, b.Y, b.Z);
        return db < da ? 2 : 1;
    }

    // * Evaluates combat, information, probability, and mode-specific rules
    private bool PassesSituationalCheck(
        CCSPlayerController bot, CCSPlayerPawn pawn, GrenadeData g, string gtype,
        List<CCSPlayerController> allControllers, FlashTargetEvaluation? flashEvaluation)
    {
        // Never pull out a mid-round grenade while actively fighting; for round-start TeamTag cross utility (e.g. Dust2 CT Mid Doors HE),
        // ignore distant >750u sniper LoS across Mid and only abort on close threats or recent fire/damage.
        bool isOpeningCrossUtility = !string.IsNullOrEmpty(g.TeamTag)
            && _freezeEndTime > 0f && Server.CurrentTime - _freezeEndTime <= 10f;
        if (isOpeningCrossUtility)
        {
            if (FiredRecently(bot, 0.9f) || TookDamageRecently(bot, 0.9f) || IsCloseEnemyVisible(bot, pawn, 750f))
                return false;
        }
        else if (IsInActiveCombat(bot, pawn, allControllers)) return false;

        var bombEntity = Utilities
            .FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4")
            .FirstOrDefault(b => b.IsValid && b.BombTicking && !b.BombDefused);

        //  He / Molotov decision
        if (gtype is "he" or "molotov")
        {
            // No HE/molotov within 1s of this bot firing.
            if (FiredRecently(bot, 1f)) return false;

            float lx = g.LandingPosition.X, ly = g.LandingPosition.Y, lz = g.LandingPosition.Z;

            // Don't throw molotov into existing smoke
            if (gtype == "molotov")
            {
                float now = Server.CurrentTime;
                foreach (var cd in _cooldowns)
                {
                    if (cd.ExpiresAt <= now) continue;
                    var smokeRecord = FindMapGrenade(cd.GrenadeId, "smoke");
                    if (smokeRecord == null) continue;
                    float sx = smokeRecord.LandingPosition.X, sy = smokeRecord.LandingPosition.Y, sz = smokeRecord.LandingPosition.Z;
                    float ddx = lx - sx, ddy = ly - sy, ddz = lz - sz;
                    if (ddx * ddx + ddy * ddy + ddz * ddz < 200f * 200f) return false;
                }
            }

            // Opening HE or molotov by map.
            float openWindow = GetOpeningScheduleSecs(bot.TeamNum);
            bool isEarlyWindow = _freezeEndTime > 0f && Server.CurrentTime - _freezeEndTime <= openWindow;
            if (IsDust2CrossHe(g))
                return bot.TeamNum == 3 && isEarlyWindow && !dust2CrossHeReleased && Dust2CrossHeBlastClear(bot,g);
            bool isTaggedOpeningDamage = isEarlyWindow && !string.IsNullOrEmpty(g.TeamTag)
                && PassesTeamAndScheduleCheck(bot, g);
            var earlyKey = (bot.TeamNum, gtype);
            bool allowGenericOpeningControl = (_freezeEndTime > 0f && Server.CurrentTime - _freezeEndTime <= 12f)
                && !Server.MapName.Equals("de_dust2", StringComparison.OrdinalIgnoreCase)
                && _earlyDamageByTeam.GetValueOrDefault(earlyKey) < 1
                && (!_competitiveMatch || PendingLineups(bot.TeamNum,gtype)==0);

            if (isTaggedOpeningDamage || allowGenericOpeningControl)
            {
                float p = isTaggedOpeningDamage ? 0.88f : 0.65f;
                if (Random.Shared.NextDouble() < p)
                {
                    // Only a confirmed spawn consumes the opening allowance in a match.
                    if(!_competitiveMatch)_earlyDamageByTeam[earlyKey] = _earlyDamageByTeam.GetValueOrDefault(earlyKey) + 1;
                    return true;
                }
            }

            // Synchronized T Execute clearing molotov (pre-clear site angles during Execute window!)
            if (gtype == "molotov" && bot.TeamNum == 2 && !_executeMollyUsedT && IsInExecuteWindow(2))
            {
                int execSite = GetTeamExecuteSite(2);
                if (execSite is 1 or 2 && NearestSiteForLanding(g.LandingPosition) == execSite)
                {
                    if (_matchInventory && motions.Values.Any(m=>m.Team==2 && m.SpawnedAt<0 &&
                        m.Lineup?.GrenadeType=="molotov"))return false;
                    if (!_matchInventory) _executeMollyUsedT=true;
                    return true;
                }
            }

            // Post-plant Pro Utility: T delay molly/HE on bomb/choke & CT retake corner-clearing molly!
            if (bombEntity?.AbsOrigin != null)
            {
                var bp = bombEntity.AbsOrigin;
                float distToBomb = Dist3D(lx, ly, lz, bp.X, bp.Y, bp.Z);
                if (bot.TeamNum == 2 && distToBomb <= 420f)
                {
                    bool urgent = (_competitiveMatch ? RecentDefuseCue() : bombEntity.BeingDefused) || (bombEntity.C4Blow - Server.CurrentTime <= 22f
                        && allControllers.Any(c => c.IsValid && c.TeamNum == 3 && TeamHasInformationOn(2, c, allControllers)));
                    if (urgent) return true;
                }
                else if (bot.TeamNum == 3 && !bombEntity.BeingDefused && distToBomb is >= 160f and <= 650f)
                {
                    if (Random.Shared.NextDouble() < 0.78) return true;
                }
            }

            // CT Anti-Rush Delay Molotov (strict fog-of-war: GetCtThreatSite is only set on real sightings/deaths!)
            if (gtype == "molotov" && bot.TeamNum == 3 && bombEntity == null)
            {
                int threatSite = GetCtThreatSite();
                if (threatSite is 1 or 2 && NearestSiteForLanding(g.LandingPosition) == threatSite)
                {
                    if (Random.Shared.NextDouble() < 0.82) return true;
                }
            }

            var nearbyEnemies = allControllers
                .Where(target => EnemyNearDamageLineup(bot, target, g.LandingPosition, 220f))
                .ToList();
            if (nearbyEnemies.Count == 0) return false;

            if (!_competitiveMatch && _botNadesMode is ("normal" or "more" or "less"))
            {
                bool anyInfo = nearbyEnemies.Any(e => TeamHasInformationOn(bot.TeamNum, e, allControllers));
                if (!anyInfo)
                {
                    RegisterProbFailCooldown(bot.TeamNum, g.Id);
                    return false;
                }
            }
        }

        // Flash decision (Zero wallhack + strict anti-teamflash!)
        if (gtype == "flash")
        {
            if (WillFlashBlindTeammates(bot, g, allControllers)) return false;

            // 1. Pro support pop-flash for entry fragger
            if (IsSupportPopFlashForEntry(bot, pawn, g, allControllers)) return true;

            // 2. Synchronized T Execute entry flash
            bool inExecFlash = bot.TeamNum == 2 && IsInExecuteWindow(2)
                && GetTeamExecuteSite(2) is int es and (1 or 2) && NearestSiteForLanding(g.LandingPosition) == es;
            if (inExecFlash) return true;
            var call=Brief(bot.Slot);
            if(call.Phase==5 && NearestSiteForLanding(g.LandingPosition)==call.Site)return true;

            // 3. CT Retake flash into planted site
            if (bombEntity?.AbsOrigin != null && bot.TeamNum == 3 && !bombEntity.BeingDefused)
            {
                var bp = bombEntity.AbsOrigin;
                if (Dist3D(g.LandingPosition.X, g.LandingPosition.Y, g.LandingPosition.Z, bp.X, bp.Y, bp.Z) <= 900f)
                    return Random.Shared.NextDouble() < 0.85;
            }

            // 4. Signature opening flash (e.g. Long corner flash, Banana flash)
            if (!string.IsNullOrEmpty(g.TeamTag) && PassesTeamAndScheduleCheck(bot, g))
                return Random.Shared.NextDouble() < 0.72;

            // 5. Mid-round spontaneous flash: ONLY throw when our team actually has sound/sight info on a blindable enemy!
            var blindableEnemies = flashEvaluation?.BlindableEnemies
                ?? EvaluateFlashTargets(bot, g, allControllers).BlindableEnemies;
            if (blindableEnemies.Count == 0) return false;

            bool teamHasInfo = blindableEnemies.Any(e => TeamHasInformationOn(bot.TeamNum, e, allControllers));
            if (!teamHasInfo)
            {
                RegisterProbFailCooldown(bot.TeamNum, g.Id);
                return false;
            }
        }

        // Smoke selection uses the current order, reported contacts and existing effects.
        if (gtype == "smoke")
        {
            float lx = g.LandingPosition.X, ly = g.LandingPosition.Y, lz = g.LandingPosition.Z;

            // Smoke Overlap Check < 250u
            bool tooClose = _cooldowns
                .Where(c => c.ExpiresAt > Server.CurrentTime)
                .Select(c => FindMapGrenade(c.GrenadeId))
                .Any(d => d != null
                       && string.Equals(d.GrenadeType, "smoke", StringComparison.OrdinalIgnoreCase)
                       && Dist3D(lx, ly, lz, d.LandingPosition.X, d.LandingPosition.Y, d.LandingPosition.Z) < 250f);
            if (tooClose) return false;

            // Never pull out a smoke with an enemy within 420u
            var botPos = pawn.AbsOrigin;
            if (botPos != null)
            {
                foreach (var p in allControllers)
                {
                    if (!p.IsValid || !p.PawnIsAlive || (int)p.TeamNum == bot.TeamNum || p.TeamNum is not (2 or 3)) continue;
                    if(_competitiveMatch) {
                        var info=Report(bot.TeamNum,p);
                        if(info.Kind>0 && Dist3D(botPos.X,botPos.Y,botPos.Z,info.X,info.Y,info.Z)<420f)return false;
                        continue;
                    }
                    var pp = GetActiveLivePawn(p)?.AbsOrigin;
                    if (pp != null && Dist3D(botPos.X, botPos.Y, botPos.Z, pp.X, pp.Y, pp.Z) < 420f)
                        return false;
                }
            }

            // Allow up to 3 opening smokes per team (e.g. Mirage VIP + Top Mid + Stairs)
            if ((_botNadesMode == "normal" || _botNadesMode == "less") && _freezeEndTime > 0f && Server.CurrentTime - _freezeEndTime < FirstSmokeWindow)
            {
                _earlySmokeCountByTeam.TryGetValue(bot.TeamNum, out int cnt);
                if (cnt + (_matchInventory?PendingLineups(bot.TeamNum,"smoke"):0) >= 3) return false;
            }

            // Signature opening TeamTag smokes (Mirage VIP smoke, Dust2 Xbox smoke, CT Cross smoke, etc.)
            if (!string.IsNullOrEmpty(g.TeamTag) && PassesTeamAndScheduleCheck(bot, g))
            {
                return Random.Shared.NextDouble() < 0.92;
            }

            // Post-plant smokes: CT retake isolation smokes & T choke-blocking smokes (only near planted site!)
            if (bombEntity?.AbsOrigin != null)
            {
                var bp = bombEntity.AbsOrigin;
                if (Dist3D(lx, ly, lz, bp.X, bp.Y, bp.Z) > 1050f) return false;
                if (bot.TeamNum == 3) return Random.Shared.NextDouble() < 0.88;
                bool ctHeardOrSeen = allControllers.Any(c => c.IsValid && c.TeamNum == 3 && TeamHasInformationOn(2, c, allControllers));
                return ctHeardOrSeen && Random.Shared.NextDouble() < 0.85;
            }

            // T Execute / Active Plan Smokes: throw smokes for target site WITHOUT wallhacking CT positions!
            if (bot.TeamNum == 2)
            {
                var attack=Brief(bot.Slot);
                int execSite=attack.Phase==5?attack.Site:GetTeamExecuteSite(2);
                if (execSite is 1 or 2)
                {
                    int landSite = NearestSiteForLanding(g.LandingPosition);
                    if (landSite is 1 or 2 && landSite != execSite) return false;
                    float execProb = IsInExecuteWindow(2) ? 0.96f : 0.82f;
                    return Random.Shared.NextDouble() < execProb;
                }
            }
            else if (bot.TeamNum == 3)
            {
                int threatSite = GetCtThreatSite();
                if (threatSite is 1 or 2 && NearestSiteForLanding(g.LandingPosition) == threatSite)
                    return Random.Shared.NextDouble() < 0.92;
            }

            // General map-control / defensive resmoke (require either early-mid map control phase or real team info)
            bool midControlPhase = _freezeEndTime > 0f && Server.CurrentTime - _freezeEndTime <= 50f;
            bool hasAnyTeamInfo = allControllers.Any(e => e.IsValid && e.TeamNum is 2 or 3 && e.TeamNum != bot.TeamNum
                && TeamHasInformationOn(bot.TeamNum, e, allControllers));
            if (!midControlPhase && !hasAnyTeamInfo) return false;

            if (Random.Shared.NextDouble() >= 0.65) return false;
        }

        return true;
    }
    // Nades that only trigger at round start
    // * Validates team tags and early-round throw schedules
    private bool PassesTeamAndScheduleCheck(CCSPlayerController bot, GrenadeData g)
    {
        if (string.IsNullOrEmpty(g.TeamTag)) return true;

        string botTeamTag = bot.TeamNum == (int)CsTeam.CounterTerrorist ? "CT" : "T";
        if (g.TeamTag != botTeamTag) return false;

        string scheduleKey = $"{Server.MapName.ToLower()}_{g.TeamTag}";
        if (ThrowSchedule.TryGetValue(scheduleKey, out float maxSecs))
        {
            if (_freezeEndTime <= 0f) return false;
            if (Server.CurrentTime - _freezeEndTime > maxSecs) return false;
        }

        return true;
    }

    // True when a teammate is pushing ahead toward the flash landing spot and won't be blinded (classic support pop-flash).
    private bool IsSupportPopFlashForEntry(CCSPlayerController thrower, CCSPlayerPawn throwerPawn,
        GrenadeData g, List<CCSPlayerController> allControllers)
    {
        return SupportRecipient(thrower,throwerPawn,g,allControllers,false)>0;
    }
    private int SupportRecipient(CCSPlayerController thrower,CCSPlayerPawn throwerPawn,GrenadeData g,
        List<CCSPlayerController> allControllers,bool claim)
    {
        if (throwerPawn.AbsOrigin == null) return 0;
        if(_competitiveMatch)EnsureMatchCallsBridge();
        float tx = throwerPawn.AbsOrigin.X, ty = throwerPawn.AbsOrigin.Y, tz = throwerPawn.AbsOrigin.Z;
        float lx = g.LandingPosition.X, ly = g.LandingPosition.Y, lz = g.LandingPosition.Z;
        float throwerDistToFlash = Dist3D(tx, ty, tz, lx, ly, lz);

        var brief=Brief(thrower.Slot);
        IEnumerable<CCSPlayerController> order=allControllers;
        if(_competitiveMatch && brief.Lead>=0)
            order=order.OrderBy(p=>!p.IsValid?4:!p.IsBot?0:p.Slot==brief.Lead?1:p.Slot==brief.Second?2:3);
        foreach (var mate in order)
        {
            if (!mate.IsValid || mate.Slot == thrower.Slot || mate.TeamNum != thrower.TeamNum) continue;
            var mp = GetActiveLivePawn(mate);
            if (mp?.AbsOrigin == null || mp.EyeAngles == null) continue;
            float distBetween = Dist3D(tx, ty, tz, mp.AbsOrigin.X, mp.AbsOrigin.Y, mp.AbsOrigin.Z);
            if (distBetween < 100f || distBetween > 610f || Math.Abs(mp.AbsOrigin.Z-tz)>115f) continue;

            // Teammate must be ahead of thrower (closer to the flash landing zone).
            float mateDistToFlash = Dist3D(mp.AbsOrigin.X, mp.AbsOrigin.Y, mp.AbsOrigin.Z, lx, ly, lz);
            if (mateDistToFlash >= throwerDistToFlash - 60f) continue;

            // Make sure the flash won't full-blind our own entry teammate (behind them or outside their 65° view cone).
            float yawToFlash = MathF.Atan2(ly - mp.AbsOrigin.Y, lx - mp.AbsOrigin.X) * 180f / MathF.PI;
            float deltaYaw = MathF.Abs(((yawToFlash - mp.EyeAngles.Y + 540f) % 360f) - 180f);
            if (deltaYaw <= 65f && (!_competitiveMatch || FlashHasLoS(g.LandingPosition,
                mp.AbsOrigin.X,mp.AbsOrigin.Y,mp.AbsOrigin.Z+Math.Clamp(mp.ViewOffset.Z,42f,68f)))) continue;
            if(!_competitiveMatch)return 1;
            int ticket=_supportOffer?.Invoke(thrower.Slot,mate.Slot,lx,ly,lz,claim)??0;
            if(ticket>0)return ticket;
        }
        return 0;
    }

    // * Evaluates living and blindable enemies once for a flash decision
    private FlashTargetEvaluation EvaluateFlashTargets(CCSPlayerController bot, GrenadeData g,
        List<CCSPlayerController> allControllers)
    {
        var blindableEnemies = new List<CCSPlayerController>();
        int totalEnemies = 0;
        float lx = g.LandingPosition.X, ly = g.LandingPosition.Y, lz = g.LandingPosition.Z;
        foreach (var p in allControllers)
        {
            if (!p.IsValid || (int)p.TeamNum == bot.TeamNum) continue;
            var ep = GetActiveLivePawn(p);
            if (ep == null) continue;
            totalEnemies++;
            if (_competitiveMatch)
            {
                // Estimate coverage of the reported area. A target's unseen gaze is private.
                var info = Report(bot.TeamNum,p);
                if(info.Kind>0 && Dist3D(lx,ly,lz,info.X,info.Y,info.Z+58)<1300f &&
                   FlashHasLoS(g.LandingPosition,info.X,info.Y,info.Z+58)) blindableEnemies.Add(p);
                continue;
            }
            if (ep.AbsOrigin == null || ep.EyeAngles == null) continue;

            float viewZ = 64f;
            float eyeX = ep.AbsOrigin.X, eyeY = ep.AbsOrigin.Y, eyeZ = ep.AbsOrigin.Z + viewZ;

            float dx = lx - eyeX, dy = ly - eyeY, dz = lz - eyeZ;
            float dist2 = dx*dx + dy*dy + dz*dz;
            if (dist2 > 1300f * 1300f) continue;

            float eYawRad   =  ep.EyeAngles.Y * MathF.PI / 180f;
            float ePitchRad = -ep.EyeAngles.X * MathF.PI / 180f;
            float fwdX = MathF.Cos(ePitchRad) * MathF.Cos(eYawRad);
            float fwdY = MathF.Cos(ePitchRad) * MathF.Sin(eYawRad);
            float fwdZ = MathF.Sin(ePitchRad);

            float yawToFlash   = MathF.Atan2(dy, dx);
            float eyeYaw       = MathF.Atan2(fwdY, fwdX);
            float deltaYaw     = MathF.Abs(MathF.Atan2(MathF.Sin(yawToFlash - eyeYaw),
                                                        MathF.Cos(yawToFlash - eyeYaw)));
            float pitchToFlash = MathF.Atan2(dz, MathF.Sqrt(dx*dx + dy*dy));
            float eyePitch     = MathF.Atan2(fwdZ, MathF.Sqrt(fwdX*fwdX + fwdY*fwdY));
            float deltaPitch   = MathF.Abs(pitchToFlash - eyePitch);
            if (deltaYaw <= 0.927f && deltaPitch <= MathF.PI / 4f)  // H: ±53°, V: ±45°
            {
                // Raytrace check
                if (FlashHasLoS(g.LandingPosition, eyeX, eyeY, eyeZ))
                    blindableEnemies.Add(p);
            }
        }
        return new FlashTargetEvaluation(blindableEnemies, totalEnemies);
    }
    // Returns true if LandingPosition has unobstructed LoS to the given eye point.
    // Uses Masks.SolidBrushOnly, ignores players/props
    // * Checks world-only line of sight from a flash to an eye position
    private bool FlashHasLoS(Vec3 landing, float eyeX, float eyeY, float eyeZ)
    {
        try
        {
            var start = new Vector(landing.X, landing.Y, landing.Z);
            var end   = new Vector(eyeX, eyeY, eyeZ);

            var opts = new TraceOptions { InteractsWith = Masks.SolidBrushOnly };
            var res = Trace.TraceEndShape(start, end, options: opts);

            // fraction >= 0.99 → enemy can see the flash
            return res.Fraction >= 0.99f;
        }
        catch
        {
            return !_competitiveMatch;
        }
    }
    // Post-throw probability for flash for this bot in 12 seconds
    // * Maps the blindable enemy ratio to a replay probability
    private float GetFlashRatioThreshold(int blindable, int total)
    {
        if (total == 0) return 0f;
        // 1/1, 2/2, 3/3, 4/4, 5/5, 4/5 → 100%
        if (blindable == total) return 1f;
        if (blindable == 4 && total == 5) return 1f;
        if (blindable == 3 && total == 4) return 0.9f;
        if (blindable == 2 && total == 3) return 0.8f;
        if (blindable == 3 && total == 5) return 0.7f;
        if (blindable == 2 && total == 4) return 0.6f;
        if (blindable == 1 && total == 2) return 0.6f;
        if (blindable == 2 && total == 5) return 0.5f;
        if (blindable == 1 && total == 3) return 0.3f;
        if (blindable == 1 && total == 4) return 0.2f;
        if (blindable == 1 && total == 5) return 0.1f;
        return 0f;
    }
}
