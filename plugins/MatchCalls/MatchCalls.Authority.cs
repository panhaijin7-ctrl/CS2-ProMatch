using System;
using System.Collections.Generic;
using System.Linq;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // The game thread owns the ledger. Timers capture a receipt, never a live pawn.
    private readonly int[] callVersion = new int[4];
    private readonly Dictionary<int, int> slotVersion = new();
    private readonly Dictionary<byte, Order> manualCalls = new();
    private readonly Dictionary<byte, string> openingOrder = new();
    private readonly record struct Receipt(int Round, byte Side, int Call, int Slot, int Task);
    private Receipt Stamp(byte side, int slot = -1) =>
        new(iglEpoch,side,callVersion[side],slot,slotVersion.GetValueOrDefault(slot));
    private bool Current(Receipt key) => !betweenRounds && key == Stamp(key.Side,key.Slot);
    private bool Saving(int slot) => autoSaves.ContainsKey(slot);
    private bool Busy(int slot) => defuseJob?.Who.Slot==slot || Saving(slot) || activePlanterSlot == slot || droppedC4FetcherSlot == slot;
    private bool Reserved(int slot) => Busy(slot) || Paired(slot) || waitingWave.ContainsKey(slot) ||
        safeRotates.ContainsKey(slot) || joining.ContainsKey(slot) || crossfireMoves.ContainsKey(slot) || ctInfoPushSlot == slot;

    private void InvalidateSlot(int slot)
    {
        if(defuseJob?.Who.Slot==slot)EndDefuseJob();
        if(escortWait?.Carrier.Slot==slot)EndEscort(false,"重派");
        if(InCover(slot))FinishCover("cancel",true);
        ForgetProgress(slot);
        RevokeCooperation(slot);
        slotVersion[slot] = slotVersion.GetValueOrDefault(slot)+1;
        waitingWave.Remove(slot);
        if(coverShift?.Slot==slot)coverShift=null;
        relief.Remove(slot);
    }

    // Remove every old *writer* before granting a new movement goal. A late
    // Release from one of these controllers must never cancel the new goal.
    private void Withdraw(int slot, string why)
    {
        InvalidateSlot(slot);
        StopStealthWalk(slot);
        if (activePlanterSlot==slot) StopPlantEnforcement();
        if (lurk?.Slot==slot) StopLurk(why);
        if (openingMoves.ContainsKey(slot)) GiveUpOpening(slot,why);
        if (droppedC4FetcherSlot==slot) droppedC4FetcherSlot=-1;
        if (ctInfoPushSlot==slot) ctInfoPushSlot=-1;
        bombZoneEnteredAt.Remove(slot);
        assigned.Remove(slot);
        aiControlledSlots.Remove(slot);
        safeRotates.Remove(slot);
        crossfireMoves.Remove(slot);joining.Remove(slot);
        navigation?.Release(slot);
    }

    private void NewCall(byte side, string reason)
    {
        if(side==2){ResetEscort();collection=null;EndClimb("战术切换",false);}
        if(side==3)EndDefuseJob();
        if(side==3 && looseWatch!=null)EndWatch("改令",false);
        StopQuery(side,"战术已切换");
        if(side==2)ClearScreen();
        ClearProgress(side);
        ClearCooperation(side);
        ++callVersion[side];
        foreach (var k in waitingWave.Where(k=>k.Value.Side==side).Select(k=>k.Key).ToArray())
        {
            waitingWave.Remove(k);
            if(assigned.Remove(k))navigation?.Release(k);
            aiControlledSlots.Remove(k);
        }
        iglDirectTargetSite.Remove(side);
        executeUtilityUntil.Remove(side);
        if(side==2) lastTExecuteCommitAt=-99f;
        if(side==3) {
            ctThreatSite=0; ctThreatUntil=0; ClearRelief();
            ctIntelRotateState=default; rotationStrength=0;
        }
        Logger.LogInformation("decision team={Side} revision={Rev} reason={Why}",side,callVersion[side],reason);
    }
    private void AcceptManual(byte side,Order order)
    {
        ManualPriority(side);
        MarkPlayerDirected(side);
        DisarmOpening(side);
        NewCall(side,"human/"+order);
        openingOrder.Remove(side);
        iglLastPlan.Remove(side);
        if(order==Order.Release) {
            manualCalls.Remove(side);
            saveManualTeams.Remove(side);
            playerDirectedSides.Remove(side);
            iglMidRoundBudget.Remove(side);
            if(side==2) playerDirectedT=false;
        } else manualCalls[side]=order;
        if(side==2) StopLurk("human");
        foreach (var p in LivePlayers().Where(x=>x.TeamNum==side && IsAvailableBot(x))) {
            if (p.Slot==activePlanterSlot && Arming()) continue;
            Withdraw(p.Slot,"human");
        }
        if (order is Order.A or Order.B)
            SetExecute(side,order==Order.B);
    }

    private bool ProposalCurrent(Receipt request,bool mid,float requestedAt,int aliveAtRequest)
    {
        if (!Current(request) || Rules() is not {WarmupPeriod:false,BombPlanted:false} rules) return false;
        byte side=request.Side;
        if (playerDirectedSides.Contains(side) || pending.ContainsKey(side)) return false;
        if (plans.TryGetValue(side,out var p) && (!mid || p.Caller!=0)) return false;
        if (!mid && rules.FreezePeriod) return true;
        var players=LivePlayers().ToArray();
        if (!mid) return Server.CurrentTime-openingAt is >=0 and <=.75f &&
            !players.Any(b=>b.TeamNum==side && (Reserved(b.Slot) || b.IsBot && Fighting(b)));
        return !rules.FreezePeriod && Server.CurrentTime-requestedAt is >=0 and <=VisualMemory &&
            players.Length==aliveAtRequest && !players.Any(b=>b.TeamNum==side && Saving(b.Slot)) &&
            !(side==2 && IsTCommittedToSite());
    }
    private bool AllowsObjective(int slot) =>
        !Saving(slot) && (!manualCalls.TryGetValue(2,out var call) ||
            call is not (Order.Save or Order.Hold or Order.Follow));
    private void SetExecute(byte side,bool toB)
    {
        iglDirectTargetSite[side]=toB?2:1;
        if(side==2) lastTExecuteCommitAt=Server.CurrentTime;
        TriggerExecuteUtilityWindow(side,6.5f);
    }
    private void RecordAccepted(byte team,Order order,bool opening)
    {
        iglLastPlan[team]=order.ToString();
        if(opening) openingOrder.TryAdd(team,order.ToString());
    }
    private void ClearAuthority()
    {
        collection=null;ClearScreen(); ClearCooperation(); nextFormation=0;
        manualCalls.Clear(); waitingWave.Clear(); slotVersion.Clear();
        openingOrder.Clear(); iglLastPlan.Clear();
        ++callVersion[2]; ++callVersion[3];
    }
    public static int UtilityOrder(int side,int slot)
    {
        var self=activeInstance;
        if (self==null || side is not (2 or 3)) return 0;
        if (self.WaitsForCarry(slot) || self.Busy(slot) || (self.Paired(slot) && self.midCover?.Owner.Slot!=slot) || self.manualCalls.GetValueOrDefault((byte)side)==Order.Save) return -1;
        return self.callVersion[side];
    }
    public static bool HasMatchAuthority() => activeInstance != null;
}
