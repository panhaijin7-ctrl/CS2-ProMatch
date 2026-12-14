using System;
using System.Collections.Generic;
using System.Linq;
using BotControllerApi;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private readonly PluginCapability<IBotControllerApi> intelControllerCap = new("botcontroller:api");
    private IBotControllerApi? intelController;
    private readonly Dictionary<int, (long Token, float ExpiresAt)> stealthWalkTokens = new();
    private sealed record SafeRotateState(byte Team, uint Pawn, Point Pivot, int TargetSiteIdx, bool TargetIsB, bool AiOwned, float Started);
    private readonly Dictionary<int, SafeRotateState> safeRotates = new();
    private readonly Dictionary<(byte Team, int SiteKey), float> siteCalloutCooldown = new();
    private (int Site, float Until) ctIntelRotateState = (0, 0f);
    private (int CountA, float FirstA, int CountB, float FirstB) tSiteUtilityCues;
    private readonly Dictionary<int, float> bombZoneEnteredAt = new();
    private int activePlanterSlot = -1;
    private long activePlantToken;
    private float activePlantExpiresAt;
    private int droppedC4FetcherSlot = -1;
    private uint lastCarrier;
    private uint lostCarrier;
    private float lostCarrierAt;
    private bool recovering;
    private int lastReportedObjective;
    private static float RecoveryCost(Point from,Point item) {
        float d=Walk(from,item);
        return SharedLevel(from,item)?d:d+1350f;
    }
    private void OnCarryChange(CCSPlayerController holder) {
        uint id=holder.PlayerPawn.Raw;
        if((recovering || lastCarrier!=0 && lastCarrier!=id) && id!=0) {
            var at=Position(holder);
            string where=AreaName(PlaceKey(holder.PlayerPawn.Value?.LastPlaceName,at,ZoneAt(at)));
            string who=ReportName(holder);
            Note(2,"队内协同",who+" 接包",where);
            TeamPrompt(2,"队内协同  ·  "+where,who+" 已接包",3);
            Logger.LogInformation("sync recovery slot={Slot} location={Place}",holder.Slot,where);
        }
        lastCarrier=id;
        recovering=false;
    }
    private bool ctInfoPushDoneThisRound;
    private int ctInfoPushSlot = -1;
    private float ctInfoPushReleaseAt;
    private bool ctFakeDefuseDoneThisRound;
    private const ulong ButtonSpeedWalk = (ulong)PlayerButtons.Speed;

    private void StopPlantEnforcement()
    {
        if (activePlanterSlot >= 0)
        {
            if (activePlantToken > 0) intelController?.CancelUsercmdInjection(activePlanterSlot, activePlantToken);
            Nav()?.Release(activePlanterSlot);
        }
        activePlanterSlot = -1;
        activePlantToken = 0;
        activePlantExpiresAt = 0f;
    }

    private void ClearProIntel(bool dropController = false)
    {
        EndClimb("回合切换",false);
        EndWatch("回合切换",false);
        collection=null;reserve=null;triedReserve=false;
        StopPlantEnforcement();
        if (droppedC4FetcherSlot >= 0)
        {
            Nav()?.Release(droppedC4FetcherSlot);
            droppedC4FetcherSlot = -1;
        }
        if (intelController != null)
        {
            foreach (var kv in stealthWalkTokens)
                intelController.CancelUsercmdInjection(kv.Key, kv.Value.Token);
        }
        foreach(var slot in footwork.Keys.ToArray())StopStep(slot);
        ClearProgress(2);ClearProgress(3);
        recovering=false;lastCarrier=lostCarrier=0;lostCarrierAt=0;lastReportedObjective=0;
        stealthWalkTokens.Clear();
        if(ctInfoPushSlot>=0)navigation?.Release(ctInfoPushSlot);
        foreach(int k in crossfireMoves.Keys) navigation?.Release(k);
        safeRotates.Clear();
        crossfireMoves.Clear();
        siteCalloutCooldown.Clear();
        ClearObservations();
        bombZoneEnteredAt.Clear();
        ctIntelRotateState = (0, 0f);
        tSiteUtilityCues = default;
        ctInfoPushDoneThisRound = false;
        ctInfoPushSlot = -1;
        ctInfoPushReleaseAt = 0f;
        ctFakeDefuseDoneThisRound = false;
        EndDefuseJob();finishingClear=false;
        checkPlant=false;retaking=false;joining.Clear();
        if (dropController) intelController = null;
    }

    private void StopStealthWalk(int slot)
    {
        if (!stealthWalkTokens.Remove(slot, out var entry)) return;
        intelController?.CancelUsercmdInjection(slot, entry.Token);
    }

    private void UpdateProIntel()
    {
        if (betweenRounds || BotsStopped()) { ClearProIntel(); return; }
        var rules = Rules();
        if (rules == null || rules.WarmupPeriod || rules.FreezePeriod) return;

        var players = LivePlayers().ToArray();
        if (players.Length == 0) return;

        UpdateSafeRotates();
        UpdateCrossfireMoves();
        UpdateC4ObjectiveEnforcer(players, rules);
        UpdateClutchStealth(players, rules);
        RecheckCover(rules);
        UpdateCtInfoPush(players, rules);
        CheckTravel(players,rules);
    }

    // Deterministic C4 Pickup & Plant Enforcer:
    // 1) If C4 is dropped on the ground and no human is grabbing it, send nearest T bot to pick it up.
    // 2) If C4 carrier stands just outside a cleared bombsite (<680u), nudge them into the plant zone.
    // 3) Once C4 carrier is inside InBombZone and not in a gunfight for >=0.55s, force-equip C4 and plant!
    private void UpdateC4ObjectiveEnforcer(CCSPlayerController[] players, CCSGameRules rules)
    {
        if (rules.BombPlanted)
        {
            reserve=null;
            StopPlantEnforcement();
            return;
        }
        var nav = Nav();
        var c4 = Utilities.FindAllEntitiesByDesignerName<CC4>("weapon_c4").FirstOrDefault(w => w.IsValid);
        float now = Server.CurrentTime;

        // Never start a lost objective on the same tick as a save. An arm already
        // started in time is permitted to finish, even during the last 2.9 s.
        if (c4?.StartedArming!=true && rules.RoundStartTime+rules.RoundTime-now<2.9f) {
            if(droppedC4FetcherSlot>=0)Withdraw(droppedC4FetcherSlot,"clock");
            StopPlantEnforcement(); bombZoneEnteredAt.Clear(); return;
        }
        if(ManageReserve(c4,players,nav,rules,now)) {
            StopPlantEnforcement();return;
        }
        // 1) Dropped C4 recovery
        if (c4 != null && !c4.OwnerEntity.IsValid && c4.AbsOrigin != null)
        {
            StopPlantEnforcement();
            var c4Pos = Point.At(c4.AbsOrigin);
            if(!recovering && lastCarrier!=0) {
                int zone=ZoneAt(c4Pos);
                if(lostCarrier==lastCarrier && now-lostCarrierAt is >=0 and <2f) {
                    // Attribute a lost route only to a real casualty, not a toss,
                    // a planned stash or the location of an unseen opponent.
                    int area=zone is 1 or 2?zone:ActiveTargetSiteForTeam(2);
                    if(area is 1 or 2)clues[2]=clues[2] with{Dropped=clues[2].Dropped|area};
                }
                string cue=zone is 1 or 2?AreaName(zone)+"掉包":"包已掉落";
                Note(2,"队内协同",cue,"就近接应");
                TeamPrompt(2,"队内协同",cue+"，就近接应",3);
                recovering=true;
            }
            bool humanNearC4 = players.Any(p => p.TeamNum == 2 && !p.IsBot && RecoveryCost(Position(p), c4Pos)<=230f);
            if (droppedC4FetcherSlot>=0 && (humanNearC4 || !AllowsObjective(droppedC4FetcherSlot) ||
                Utilities.GetPlayerFromSlot(droppedC4FetcherSlot) is not {} giver || !IsAvailableBot(giver) ||
                giver.TeamNum!=2 || !Present(giver) || Fighting(giver) || nav?.IsControlled(droppedC4FetcherSlot)!=true))
            {
                int former=droppedC4FetcherSlot;
                var old=Utilities.GetPlayerFromSlot(former);
                string why=humanNearC4?"human":old==null || !IsAvailableBot(old) || !Present(old)?"lost":
                    !AllowsObjective(former)?"order":Fighting(old)?"contact":"route";
                if(reserve is {Collect:true} stored) {
                    stored.LastRunner=former;stored.SkipUntil=now+1.5f;
                    Logger.LogInformation("flag release slot={Slot} reason={Reason}",former,why);
                }
                Withdraw(former,"fetch cancelled");
            }
            if (!humanNearC4 && nav != null)
            {
                var curFetcher = droppedC4FetcherSlot >= 0 ? Utilities.GetPlayerFromSlot(droppedC4FetcherSlot) : null;
                if (curFetcher == null || !IsAvailableBot(curFetcher) || curFetcher.TeamNum != 2 || Fighting(curFetcher))
                {
                    SendCollector(players,c4Pos,nav);
                }
            }
            return;
        }
        if (droppedC4FetcherSlot >= 0)
        {
            nav?.Release(droppedC4FetcherSlot);
            droppedC4FetcherSlot = -1;
        }

        // 2) Active C4 Carrier enforcement
        var carrier = players.FirstOrDefault(p => p.TeamNum == 2 && CarriesC4(p));
        if(carrier!=null)OnCarryChange(carrier);
        if (carrier == null || !IsAvailableBot(carrier) || carrier.HasBeenControlledByPlayerThisRound)
        {
            StopPlantEnforcement();
            return;
        }

        int slot = carrier.Slot;
        if(activePlanterSlot>=0 && activePlanterSlot!=slot)StopPlantEnforcement();
        if(!AllowsObjective(slot) && c4?.StartedArming!=true) {
            if(activePlanterSlot==slot) StopPlantEnforcement();
            bombZoneEnteredAt.Remove(slot); return;
        }
        var pawn = carrier.PlayerPawn.Value!;
        float remRound = rules.RoundStartTime + rules.RoundTime - now;

        if (pawn.InBombZone)
        {
            int area=ZoneAt(Position(carrier),pawn.LastPlaceName);
            if(area is 1 or 2 && lastReportedObjective!=area) {
                int ordered=ActiveTargetSiteForTeam(2);
                if(ordered is 1 or 2 && ordered!=area) {
                    Note(2,"队内协同","持包人已进 "+AreaName(area),ReportName(carrier)+" 到位");
                    TeamPrompt(2,"跟包  ·  "+ReportName(carrier),"包已到 "+AreaName(area),4);
                }
                lastReportedObjective=area;
            }
            // Release any navigation goal so BotNav never pulls the planter back out of the bomb zone!
            if(waitingWave.ContainsKey(slot)) InvalidateSlot(slot);
            if (assigned.Remove(slot)) nav?.Release(slot);
            safeRotates.Remove(slot);
            aiControlledSlots.Remove(slot);
            if (plans.TryGetValue(2, out var tp)) tp.Roles.Remove(slot);

            bool underThreat = pawn.Bot?.IsEnemyVisible == true && remRound > 6.0f;
            if (underThreat)
            {
                if (activePlanterSlot == slot && c4?.StartedArming!=true) StopPlantEnforcement();
                bombZoneEnteredAt[slot] = now;
                return;
            }

            if (!bombZoneEnteredAt.TryGetValue(slot, out float enteredAt))
            {
                enteredAt = now;
                bombZoneEnteredAt[slot] = now;
            }

            // If native AI is already actively arming C4, keep holding our token (don't interrupt!)
            if (c4?.StartedArming == true)
            {
                if (activePlanterSlot == slot && activePlantToken > 0 && now >= activePlantExpiresAt - 0.35f)
                {
                    intelController ??= intelControllerCap.Get();
                    activePlantToken = intelController?.InjectUsercmd(slot, (ulong)(PlayerButtons.Use | PlayerButtons.Attack), 3500) ?? 0;
                    activePlantExpiresAt = now + 3.5f;
                }
                return;
            }

            // Native AI failed to start planting after 0.55s in a safe bombsite -> force C4 equip + plant!
            if (now - enteredAt >= 0.55f && !HoldingGrenade(carrier))
            {
                intelController ??= intelControllerCap.Get();
                if (intelController != null && (activePlanterSlot != slot || now >= activePlantExpiresAt - 0.3f))
                {
                    if (activePlantToken > 0 && activePlanterSlot >= 0)
                        intelController.CancelUsercmdInjection(activePlanterSlot, activePlantToken);
                    InvalidateSlot(slot);
                    nav?.Hold(slot);
                    intelController.SwitchBotWeapon(slot, 49); // 49 = weapon_c4
                    activePlantToken = intelController.InjectUsercmd(slot, (ulong)(PlayerButtons.Use | PlayerButtons.Attack), 4200);
                    activePlanterSlot = slot;
                    activePlantExpiresAt = now + 4.2f;
                    Logger.LogInformation("pro plant enforcer triggered slot={Slot} ({Name}) in bombzone", slot, carrier.PlayerName);
                }
            }
            return;
        }

        // Outside InBombZone: clean up any active plant injection and nudge stuck carrier into nearby cleared site!
        bombZoneEnteredAt.Remove(slot);
        if (activePlanterSlot == slot) StopPlantEnforcement();

        if(nav!=null && c4?.StartedArming!=true)CheckRally(carrier,nav,now,remRound);

        if (nav != null && !Reserved(slot) && !Fighting(carrier) && !nav.IsControlled(slot) && !HasHumanPlan(2)
            && defenseA is {} siteA && defenseB is {} siteB)
        {
            var cPos = Position(carrier);
            float dA = Distance3(cPos, siteA), dB = Distance3(cPos, siteB);
            bool nearB = dB < dA;
            if(IsNukeMap) {
                // At a vent or on the ramp, Euclidean proximity alone cannot
                // decide the destination. Respect the current route.
                int here=ZoneAt(cPos,pawn.LastPlaceName);
                if(here is not (1 or 2))return;
                nearB=here==2;
            }
            // A nearby unrelated site must not grab the runner between
            // losing a navigation task and the next recovery check.
            if(iglDirectTargetSite.TryGetValue(2,out int ordered) && ordered is 1 or 2 &&
               ordered!=(nearB?2:1) && now-lastTExecuteCommitAt is >=0 and <=48 &&
               remRound>MathF.Sqrt(ordered==2?dB:dA)/150f+19f)return;
            float bestDist2 = nearB ? dB : dA;
            if (bestDist2 <= 680f * 680f)
            {
                var (aIdx, bIdx) = Sites();
                int siteIdx = nearB ? bIdx : aIdx;
                if (siteIdx >= 0 && nav.MoveToSite(slot, siteIdx))
                {
                    assigned[slot] = (2, pawn.EntityHandle.Raw, nearB ? 2 : 1);
                    aiControlledSlots.Add(slot);
                }
            }
        }
    }

    // Sound / Utility Execute cue: when 2+ T smokes/flashes detonate near a bombsite within 9s, CTs hear the execute and rotate!
    private void NoteTUtilityDetonation(Vector detPos)
    {
        var rules = Rules();
        if (betweenRounds || rules == null || rules.WarmupPeriod || rules.FreezePeriod || rules.BombPlanted) return;
        var p = Point.At(detPos);
        int area = ZoneAt(p);
        if (area is not (1 or 2) || Listener(3,p,1550f) is not {} witness) return;
        bool isB = area==2;
        float now = Server.CurrentTime;
        lastCtCue = now;
        if (isB)
        {
            int cnt = (now - tSiteUtilityCues.FirstB <= 5f) ? tSiteUtilityCues.CountB + 1 : 1;
            tSiteUtilityCues.CountB = cnt;
            if (cnt == 1) tSiteUtilityCues.FirstB = now;
            if (cnt == 2) OnCtHeardUtilityExecute(witness,toSiteB: true);
        }
        else
        {
            int cnt = (now - tSiteUtilityCues.FirstA <= 5f) ? tSiteUtilityCues.CountA + 1 : 1;
            tSiteUtilityCues.CountA = cnt;
            if (cnt == 1) tSiteUtilityCues.FirstA = now;
            if (cnt == 2) OnCtHeardUtilityExecute(witness,toSiteB: false);
        }
    }

    private void OnCtHeardUtilityExecute(CCSPlayerController listener,bool toSiteB)
    {
        int site=toSiteB?2:1;
        utilityHeard[3,site]=Server.CurrentTime+3.5f;
        if(clues[3].HeardFirst==0 && clues[3].Mass==0)clues[3]=clues[3] with{HeardFirst=site};
        string siteName = toSiteB ? "B" : "A";
        RecordTeamObservation(3, $"{siteName}听见密集爆弹道具");
        TeamPrompt(3,"听声  ·  "+ReportName(listener),AreaName(toSiteB?2:1)+"连续道具，人数不明",2);
        BroadcastTeamIntelChat(3, $"[信息 · {ReportName(listener)}] {siteName} 区连续听到道具，人数不明。");
        DirectDefence(ReadBoard(3,Server.CurrentTime),Server.CurrentTime,listener.Slot);
    }

    // Pro CT 1vX clutch mind-game: tap the bomb for ~0.45s to emit defuse sound, then break defuse to bait the T peek!
    private void TryFakeDefuseClutch(CCSPlayerController? defuser, bool hasKit)
    {
        if (ctFakeDefuseDoneThisRound || playerDirectedSides.Contains(3) || defuser == null || !IsAvailableBot(defuser) || defuser.TeamNum != 3) return;
        var bomb = LiveBomb();
        if (bomb == null) return;

        float remaining = bomb.C4Blow - Server.CurrentTime;
        float minSafeTime = hasKit ? 12.5f : 17.5f;
        if (remaining < minSafeTime) return;

        var players = LivePlayers().ToArray();
        int aliveCT = players.Count(p => p.TeamNum == 3);
        int aliveT = players.Count(p => p.TeamNum == 2);
        if (aliveCT != 1 || aliveT < 1) return;
        if (defuser.PlayerPawn.Value?.Bot?.IsEnemyVisible == true) return;

        // A tap needs a reason from the team's own recent information.
        if(bomb.AbsOrigin is not {} origin || Saving(defuser.Slot))return;
        var site=Point.At(origin);
        bool threat=Reports(3,bomb.BombSite+1,VisualMemory).Any(o=>Distance3(o.At,site)<875*875)
            || heard.Any(v=>v.Key.Side==3 && Server.CurrentTime-v.Value.Time<=SoundMemory &&
                (!IsNukeMap || HeardArea(v.Key)==bomb.BombSite+1) && Distance3(v.Value.At,site)<740*740);
        if(!threat)return;
        ctFakeDefuseDoneThisRound = true;

        int slot = defuser.Slot;
        uint pawnRaw = defuser.PlayerPawn.Raw;
        var fakeCall=Stamp(3,slot);
        AddTimer(0.45f, () =>
        {
            if (!Current(fakeCall) || Saving(slot) || !SavePlayers().Any(x=>x.Player.TeamNum==2)) return;
            var bot = Utilities.GetPlayerFromSlot(slot);
            var pawn = bot?.PlayerPawn.Value;
            var nav = Nav();
            if (bot == null || !IsAvailableBot(bot) || bot.PlayerPawn.Raw != pawnRaw || pawn?.IsDefusing != true ||
                LiveBomb() is not {} current || current.C4Blow-Server.CurrentTime<minSafeTime-.6f ||
                pawn.Bot?.IsEnemyVisible==true)return;

            intelController ??= intelControllerCap.Get();
            intelController?.InjectUsercmd(slot, (ulong)PlayerButtons.Back, 260);
            // Step ~135u off the bomb via BotNav so CS2 cleanly exits DefuseBombState and pulls the rifle up to hold the peek!
            if (nav != null && pawn.AbsOrigin != null && pawn.EyeAngles != null)
            {
                float yawRad = (pawn.EyeAngles.Y + 180f) * MathF.PI / 180f;
                var stepOff = new Point(pawn.AbsOrigin.X + MathF.Cos(yawRad) * 135f, pawn.AbsOrigin.Y + MathF.Sin(yawRad) * 135f, pawn.AbsOrigin.Z);
                nav.SafePoint(slot, stepOff);
                AddTimer(1.15f, () =>
                {
                    if (!Current(fakeCall) || Saving(slot)) return;
                    if(Utilities.GetPlayerFromSlot(slot)?.PlayerPawn.Raw==pawnRaw) Nav()?.Release(slot);
                }, CounterStrikeSharp.API.Modules.Timers.TimerFlags.STOP_ON_MAPCHANGE);
            }
            Logger.LogInformation("ct fake defuse bait slot={Slot} ({Name}) remaining={Rem:F1}s",
                slot, bot.PlayerName, remaining);
        }, CounterStrikeSharp.API.Modules.Timers.TimerFlags.STOP_ON_MAPCHANGE);
    }

    // Safe T-side mid-round rotate: if a T bot (especially C4 carrier) is committed to the opposite site,
    // route safely back through T Spawn (RouteType.Safest) instead of running through CT Spawn!
    private bool MoveBotToSiteSafely(CCSPlayerController bot, Navigation nav, int targetSiteIdx, bool targetIsB, bool aiOwned)
    {
        if(Busy(bot.Slot) || bot.PlayerPawn.Value?.IsDefusing==true)return false;
        safeRotates.Remove(bot.Slot);
        if (bot.TeamNum == 2 && defenseA is {} siteA && defenseB is {} siteB && bot.PlayerPawn.Value?.AbsOrigin != null)
        {
            var pos = Position(bot);
            var targetCenter = targetIsB ? siteB : siteA;
            var wrongCenter = targetIsB ? siteA : siteB;
            float distToTarget2 = Distance3(pos, targetCenter);
            float distToWrong2 = Distance3(pos, wrongCenter);

            // Bot is clearly on the opposite half of the map (e.g. A Long when B is called) and far from target.
            if (distToWrong2 < distToTarget2 * 0.72f && distToTarget2 > 1350f * 1350f &&
                (!CarriesC4(bot) || IsNukeMap || KnownOpposite(targetIsB?2:1,pos,bot.PlayerPawn.Value!.LastPlaceName)))
            {
                saveSpawnT ??= Spawns(2);
                if (saveSpawnT.Length > 0)
                {
                    var pivot = saveSpawnT[0];
                    // Only pivot via T Spawn if bot isn't already right at T Spawn.
                    if (Distance3(pos, pivot) > 360f * 360f)
                    {
                        nav.SafePoint(bot.Slot, pivot);
                        if (nav.IsControlled(bot.Slot))
                        {
                            safeRotates[bot.Slot] = new SafeRotateState(2, bot.PlayerPawn.Raw, pivot, targetSiteIdx, targetIsB, aiOwned, Server.CurrentTime);
                            assigned[bot.Slot] = (2, bot.PlayerPawn.Raw, -1);
                            if (aiOwned) aiControlledSlots.Add(bot.Slot);
                            Logger.LogInformation("safe rotate start slot={Slot} ({Name}) c4={C4} via T-spawn -> {Site}",
                                bot.Slot, bot.PlayerName, CarriesC4(bot), targetIsB ? "B" : "A");
                            return true;
                        }
                    }
                }
            }
        }
        bool ok = nav.MoveToSite(bot.Slot, targetSiteIdx);
        if (ok && aiOwned) aiControlledSlots.Add(bot.Slot);
        return ok;
    }

    // The site's random goal may send a defender through the far tunnel.
    // On Dust II use one short return gate, then hand back to site navigation.
    // Existing reservations and the round/call cleanup own the transfer.
    private bool StartReliefRoute(CCSPlayerController p,Navigation nav,int siteIndex,bool toB,float now) {
        var at=Position(p);
        if(Server.MapName=="de_dust2" && at.Y>1640 && (toB?at.X>530:at.X< -920)) {
            var gate=toB?new Point(72,2167,-124):new Point(-469,2180,-123);
            if(!smokeClouds.Values.Any(s=>s.Until>now && Distance3(s.At,gate)<210*210)) {
                nav.Point(p.Slot,gate);
                if(nav.IsControlled(p.Slot)){
                    safeRotates[p.Slot]=new(3,p.PlayerPawn.Raw,gate,siteIndex,toB,true,now);
                    Logger.LogInformation("support gate slot={Slot} toward={Area} from={Place}",p.Slot,toB?2:1,p.PlayerPawn.Value?.LastPlaceName);
                    return true;
                }
            }
        }
        return nav.MoveToSite(p.Slot,siteIndex);
    }

    private void UpdateSafeRotates()
    {
        if (safeRotates.Count == 0 || Nav() is not {} nav) return;
        float now = Server.CurrentTime;
        foreach (var kv in safeRotates.ToArray())
        {
            int slot = kv.Key;
            var sr = kv.Value;
            var bot = Utilities.GetPlayerFromSlot(slot);
            if (Busy(slot) || bot == null || !IsAvailableBot(bot) || bot.TeamNum != sr.Team || bot.PlayerPawn.Raw != sr.Pawn)
            {
                safeRotates.Remove(slot);
                continue;
            }
            var pos = Position(bot);
            if(sr.Team==3) {
                int area=sr.TargetIsB?2:1;
                if(WatchingDrop || Rules()?.BombPlanted!=false || DirectedHold(3) || pending.ContainsKey(3) ||
                   HasHumanPlan(3) || playerDirectedSides.Contains(3) || Busy(slot) || !Present(bot) ||
                   !assigned.TryGetValue(slot,out var a0) || a0.Pawn!=sr.Pawn || a0.Site!=area ||
                   !aiControlledSlots.Contains(slot)){
                    safeRotates.Remove(slot);
                    continue;
                }
                bool reached=Distance3(pos,sr.Pivot)<235*235 || (sr.TargetIsB?pos.X<=105:pos.X>=-525);
                if(!reached && now-sr.Started<8.25f && nav.IsControlled(slot))continue;
                safeRotates.Remove(slot);
                if(!nav.MoveToSite(slot,sr.TargetSiteIdx) && Layout() is {} layout)
                    nav.Point(slot,sr.TargetIsB?layout.B.Center:layout.A.Center);
                Logger.LogInformation("support progress slot={Slot} toward={Area} viaCT={Reached} elapsed={Elapsed:F2}",
                    slot,area,reached,now-sr.Started);
                continue;
            }
            bool arrivedPivot = Distance3(pos, sr.Pivot) <= 420f * 420f;
            bool timedOut = now - sr.Started >= 9.5f;
            bool nowCloserToTarget = defenseA is {} a && defenseB is {} b &&
                Distance3(pos, sr.TargetIsB ? b : a) < Distance3(pos, sr.TargetIsB ? a : b);

            if (arrivedPivot || nowCloserToTarget || timedOut)
            {
                safeRotates.Remove(slot);
                if (nav.MoveToSite(slot, sr.TargetSiteIdx))
                {
                    assigned[slot] = (sr.Team, sr.Pawn, sr.TargetIsB ? 2 : 1);
                    if (sr.AiOwned) aiControlledSlots.Add(slot);
                    Logger.LogInformation("safe rotate commit slot={Slot} ({Name}) -> {Site}",
                        slot, bot.PlayerName, sr.TargetIsB ? "B" : "A");
                }
            }
        }
    }

    // Pro CT habit: around 16-40s with no contact/plant and CT has 4+ alive, send 1 rotator to probe a lane, then release after 7.5s!
    private void UpdateCtInfoPush(CCSPlayerController[] players, CCSGameRules rules)
    {
        if(WatchingDrop)return;
        if (ctInfoPushSlot >= 0)
        {
            var activeProbe = Utilities.GetPlayerFromSlot(ctInfoPushSlot);
            if (activeProbe == null || !IsAvailableBot(activeProbe) || Fighting(activeProbe)
                || rules.BombPlanted || Server.CurrentTime >= ctInfoPushReleaseAt)
            {
                Nav()?.Release(ctInfoPushSlot);
                aiControlledSlots.Remove(ctInfoPushSlot);
                ctInfoPushSlot = -1;
            }
            return;
        }
        if (coverShift!=null || ctInfoPushDoneThisRound || rules.BombPlanted || playerDirectedSides.Contains(3)) return;
        float elapsed = Server.CurrentTime - openingAt;
        if (probeAfter==0) probeAfter=Random.Shared.Next(17,32);
        if (elapsed<probeAfter || elapsed>48 || Server.CurrentTime-lastCtCue<8f) return;
        var route = MapRoutes();
        if (route == null || Nav() is not {} nav) return;

        var cts = players.Where(p => p.TeamNum == 3).ToArray();
        if (cts.Length < 4) return;
        if (Server.CurrentTime<ctIntelRotateState.Until || cts.Any(p => p.PlayerPawn.Value?.Bot?.IsEnemyVisible == true)) return;

        if (defenseA is not {} a || defenseB is not {} b) return;
        bool Covered(CCSPlayerController candidate)
        {
            var here = Position(candidate);
            var own = Distance3(here,a)<Distance3(here,b)?a:b;
            return Distance3(here,own)<1150*1150 && cts.Any(m=>m.Slot!=candidate.Slot &&
                !Reserved(m.Slot) && !Fighting(m) && Distance3(Position(m),own)<900*900);
        }
        var probe = cts.Where(p => !Reserved(p.Slot) && Covered(p) && IsAvailableBot(p) && !Fighting(p) && !HoldingGrenade(p) &&
                (!nav.IsControlled(p.Slot) || aiControlledSlots.Contains(p.Slot)))
            .OrderBy(p => RosterFor(p.Slot)?.Detail(p.Slot)?.Contains("轮转") == true ? 0 : ProRole(p.Slot) == "entry" ? 1 : 2)
            .FirstOrDefault();
        if (probe == null) return;

        var pos = Position(probe);
        var lanes = Distance3(pos,a)<Distance3(pos,b)?new[]{route.A1,route.A2}:new[]{route.B1,route.B2};
        var nearestLane = lanes.OrderBy(l => Distance3(pos, l)).First();
        if (Distance3(pos, nearestLane) is < 32400f or > 1960000f) return;

        Withdraw(probe.Slot,"probe");
        nav.Point(probe.Slot, nearestLane);
        if (nav.IsControlled(probe.Slot))
        {
            ctInfoPushDoneThisRound = true;
            ctInfoPushSlot = probe.Slot;
            ctInfoPushReleaseAt = Server.CurrentTime + 7.5f;
            aiControlledSlots.Add(probe.Slot);
            Logger.LogInformation("ct info push slot={Slot} ({Name}) -> ({X:F0},{Y:F0})",
                probe.Slot, probe.PlayerName, nearestLane.X, nearestLane.Y);
        }
    }

    // Fresh sight outranks weak audio. A single utility burst cannot clear a site.
    private void TriggerCtEarlyRotate(bool toSiteB, string reason, int excludeSlot = -1)
    {
        if(WatchingDrop)return;
        if(betweenRounds || Rules()?.BombPlanted==true)return;
        if (playerDirectedSides.Contains(3) || pending.ContainsKey(3) || DirectedHold(3)) return;
        if (plans.TryGetValue(3, out var ap) && ap.Caller != 0) return;
        if (defenseA is not {} siteA || defenseB is not {} siteB || Nav() is not {} nav) return;

        int reqSite = toSiteB ? 2 : 1;
        bool isC4 = reason == "c4";
        bool breach=reason=="breach",front=reason=="front";
        int strength = isC4 || breach ? 3 : reason is "rush" or "ai-igl" ? 2 : 1;
        if(strength==1 && coverShift!=null) return;
        float now = Server.CurrentTime;
        bool same = ctIntelRotateState.Site==reqSite;
        if(!breach && now<ctIntelRotateState.Until && ((same && rotationStrength>=strength) ||
           !same && (strength==1 || rotationStrength>=strength && strength<3 &&
            Reports(3,3-reqSite,Corroboration).Length>0)))return;
        if (strength<3 && reason!="split" && Reports(3,3-reqSite,Corroboration).Length>0) return;
        if (reason=="ai-igl") {
            var check=DefenceFor(ReadBoard(3,now));
            if(check.Site!=reqSite || check.Level<2)return;
        }
        MarkCtThreatSite(toSiteB,strength==1?3f:6f);
        var cts = LivePlayers().Where(p => p.TeamNum == 3).ToArray();
        var farSite = toSiteB ? siteA : siteB;
        var targetSite = toSiteB ? siteB : siteA;

        bool urgent=breach || isC4;
        bool FreeForRescue(CCSPlayerController p) => urgent && !Busy(p.Slot) && !InCover(p.Slot) &&
            !OnWatch(p.Slot) && !Climbing(p.Slot) && !waitingWave.ContainsKey(p.Slot) &&
            !joining.ContainsKey(p.Slot) && !crossfireMoves.ContainsKey(p.Slot) && !flashLinks.ContainsKey(p.Slot);
        var farDefenders = cts.Where(p => (!Reserved(p.Slot) || FreeForRescue(p)) && Present(p) && IsAvailableBot(p) &&
            p.Slot!=excludeSlot && !HoldingGrenade(p) && !Fighting(p) &&
            (!nav.IsControlled(p.Slot) || aiControlledSlots.Contains(p.Slot)) &&
            (urgent ? !AlreadyHelping(p,reqSite,targetSite,nav) :
              BaseArea(p,ap,siteA,siteB)!=reqSite && Intent(p)!=reqSite))
            .OrderBy(p=>BaseArea(p,ap,siteA,siteB)==3?0:
                ap?.Roles.GetValueOrDefault(p.Slot)?.Job==Duty.Anchor?3:
                RosterFor(p.Slot)?.Detail(p.Slot)?.Contains("轮转")==true?1:2)
            .ThenBy(p=>Distance3(Position(p),targetSite)).ToArray();
        int already=cts.Count(p=>DefendedZone(p)==reqSite);
        int rotateCount=Reinforcements(farDefenders.Length,
            farDefenders.Any(d=>BaseArea(d,ap,siteA,siteB)==3),cts.Length,already,strength,reason=="split",isC4);
        if(urgent){
            int present=cts.Count(p=>AlreadyHelping(p,reqSite,targetSite,nav));
            bool opposite=Reports(3,3-reqSite,VisualMemory).Length>0;
            rotateCount=UrgentSupport(cts.Length,present,farDefenders.Length,opposite,isC4);
        } else if(front && farDefenders.Length>0 && cts.Length>=3 &&
                    cts.Count(p=>AlreadyHelping(p,reqSite,targetSite,nav))<Math.Min(3,cts.Length-1))rotateCount=1;
        if (rotateCount == 0) return;

        var (aIdx, bIdx) = Sites();
        int targetIdx = toSiteB ? bIdx : aIdx;
        if (targetIdx < 0) return;

        int moved = 0;
        for (int i = 0; i < rotateCount; i++)
        {
            var r = farDefenders[i];
            int original=BaseArea(r,ap,siteA,siteB);
            var old=ap?.Roles.GetValueOrDefault(r.Slot);
            var previous=old?.Job??Duty.Cover;
            var previousCall=relief.GetValueOrDefault(r.Slot) ??
                (coverShift?.Slot==r.Slot?coverShift:null);
            Withdraw(r.Slot,"intelligence");
            if (StartReliefRoute(r, nav, targetIdx, toSiteB, now))
            {
                assigned[r.Slot] = (3, r.PlayerPawn.Raw, reqSite);
                aiControlledSlots.Add(r.Slot);
                if (ap!=null && ap.Roles.TryGetValue(r.Slot,out var role)) {
                    SetPost(role,reqSite,Duty.Cover);ReportRoles(ap);
                }
                if(previousCall?.Pawn==r.PlayerPawn.Raw) {
                    original=previousCall.Original;previous=previousCall.Job;
                }
                var loan=new Shift(r.Slot,r.PlayerPawn.Raw,reqSite,original,now+(strength==1?6.5f:9f),previous);
                if(original!=reqSite) {
                    if(strength==1)coverShift=loan;else relief[r.Slot]=loan;
                }
                moved++;
                Logger.LogInformation("intel rotation slot={Slot} ({Name}) -> {Site} reason={Reason}",
                    r.Slot, r.PlayerName, toSiteB ? "B" : "A", reason);
            }
        }
        if(moved>0) {
            ClearCooperation(3);
            ++callVersion[3];
            Track(3,"队内协同",toSiteB?"支援 B":"支援 A",reason switch {
                "breach"=>"点内交火已确认，提前回防","front"=>"守点队员接触，先来一人",
                "utility-exec"=>"连续道具，暂借一人","split"=>"两侧有接触，机动位支援",
                "under-pressure"=>"目击与队友信号一致，暂借一人","c4"=>"看到带包队员",
                _=>"多名对手现身，保留另一侧队员"},moved);
            rotationStrength=strength;
            ctIntelRotateState=(reqSite,now+(breach?10f:6.5f));
        }
    }

    // Pro/human stealth discipline: clutchers (1vX/2vX) and lurkers shift-walk when closing in on enemies.
    private void UpdateClutchStealth(CCSPlayerController[] players, CCSGameRules rules)
    {
        intelController ??= intelControllerCap.Get();
        if (intelController == null) return;

        int aliveT = players.Count(p => p.TeamNum == 2);
        int aliveCT = players.Count(p => p.TeamNum == 3);
        var activeSlots = new HashSet<int>();

        foreach (var bot in players)
        {
            if (!IsAvailableBot(bot)) continue;
            int slot = bot.Slot;
            var pawn = bot.PlayerPawn.Value!;
            int teamAlive = bot.TeamNum == 2 ? aliveT : aliveCT;
            int enemyAlive = bot.TeamNum == 2 ? aliveCT : aliveT;
            bool isLurker = ProRole(slot) == "lurk" || lurk?.Slot == slot;
            bool isClutch = teamAlive <= 2 && enemyAlive >= 1;

            bool shouldWalk = !Busy(slot) && !waitingWave.ContainsKey(slot) && (isClutch || isLurker)
                && !pawn.InBuyZone
                && !pawn.IsDefusing
                && pawn.BlindUntilTime <= Server.CurrentTime
                && !Fighting(bot)
                && pawn.Bot?.IsEnemyVisible != true
                && !HoldingGrenade(bot)
                && !intelController.IsLocked(slot, LockKind.All);

            if (shouldWalk)
            {
                // STRICT ZERO-WALLHACK: never read unspotted enemy coordinates! Walk based on objective proximity & round clock like a real human.
                var pos = Position(bot);
                float now = Server.CurrentTime;
                if (rules.BombPlanted && LiveBomb() is { AbsOrigin: not null } planted)
                {
                    float remC4 = planted.C4Blow - now;
                    float urgentCutoff = bot.TeamNum == 3 ? 16.5f : 9.0f;
                    shouldWalk = remC4 > urgentCutoff && Distance3(pos, Point.At(planted.AbsOrigin)) <= 1450f * 1450f;
                }
                else if (isLurker)
                {
                    shouldWalk = now - openingAt >= 7.0f;
                }
                else
                {
                    float remRound = rules.RoundStartTime + rules.RoundTime - now;
                    bool nearAnySite = defenseA is {} sa && defenseB is {} sb &&
                        (Distance3(pos, sa) <= 1500f * 1500f || Distance3(pos, sb) <= 1500f * 1500f);
                    shouldWalk = now - openingAt >= 12.0f && remRound > 22.0f && nearAnySite;
                }
            }

            if (shouldWalk)
            {
                activeSlots.Add(slot);
                float now = Server.CurrentTime;
                if (!stealthWalkTokens.TryGetValue(slot, out var existing) || existing.ExpiresAt - now < 0.35f)
                {
                    if (stealthWalkTokens.ContainsKey(slot)) StopStealthWalk(slot);
                    long tok = intelController.InjectUsercmd(slot, ButtonSpeedWalk, 800);
                    if (tok > 0) stealthWalkTokens[slot] = (tok, now + 0.80f);
                }
            }
            else
            {
                StopStealthWalk(slot);
            }
        }

        foreach (int s in stealthWalkTokens.Keys.Where(k => !activeSlots.Contains(k)).ToArray())
            StopStealthWalk(s);
    }

    private static bool IsSpottedInMask(CCSPlayerController observer, CCSPlayerController target)
    {
        var targetPawn = target.PlayerPawn.Value;
        if (targetPawn == null || !targetPawn.IsValid) return false;
        try
        {
            var spottedState = targetPawn.EntitySpottedState;
            int slot = observer.Slot;
            if (spottedState != null && slot >= 0)
            {
                var mask = spottedState.SpottedByMask;
                int word = slot / 32;
                int bit = slot % 32;
                if (word >= 0 && word < mask.Length && (mask[word] & (1u << bit)) != 0)
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static void BroadcastTeamIntelChat(byte side, string msg)
    {
        foreach (var p in Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller"))
        {
            if (p.IsValid && !p.IsBot && !p.IsHLTV && p.TeamNum == side)
                p.PrintToChat(msg);
        }
    }
}
