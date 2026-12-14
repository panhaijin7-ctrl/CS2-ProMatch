using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    // Only immutable snapshots leave the game thread. Coalesce writes by path;
    // loss of a status file must not stall the server or block an order.
    private sealed class SnapshotWriter
    {
        private readonly object gate=new();
        private readonly Dictionary<string,byte[]> next=new();
        private bool busy;
        private volatile string? failure;
        public string? Error => failure;
        public void Submit(string file,byte[] body) {
            lock(gate) {
                next[file]=body;
                if(busy)return;
                busy=true;
            }
            _=Task.Run(Flush);
        }
        private async Task Flush() {
            while(true) {
                KeyValuePair<string,byte[]> job;
                lock(gate) {
                    if(next.Count==0){busy=false;return;}
                    job=next.First();next.Remove(job.Key);
                }
                string stage=job.Key+"."+Guid.NewGuid().ToString("N")+".tmp";
                try {
                    await File.WriteAllBytesAsync(stage,job.Value).ConfigureAwait(false);
                    for(int i=0;;i++){
                        try {File.Move(stage,job.Key,true);break;}
                        catch(Exception ex) when(i<6 && ex is IOException or UnauthorizedAccessException){
                            await Task.Delay(25*(i+1)).ConfigureAwait(false);
                        }
                    }
                } catch(Exception ex) {
                    failure=Path.GetFileName(job.Key)+" "+ex.GetType().Name;
                    try {File.Delete(stage);} catch {}
                }
            }
        }
    }
    private readonly SnapshotWriter snapshots=new();
    private sealed record SideReport
    {
        public byte Side {get;init;}
        public string Team {get;set;}="";
        public string[] OpeningRoles {get;set;}=Array.Empty<string>();
        public string SuggestedOpening {get;set;}="";
        public string OpeningWhy {get;set;}="";
        public int OpeningMs {get;set;}=-1;
        public string Inventory {get;set;}="";
        public string Opening {get;set;}="";
        public string OpeningSource {get;set;}="";
        public string Current {get;set;}="";
        public string Source {get;set;}="";
        public string Why {get;set;}="";
        public string ModelState {get;set;}="idle";
        public string Model {get;set;}="";
        public string Proposed {get;set;}="";
        public string Description {get;set;}="";
        public int Latency {get;set;}=-1;
        public int Assigned {get;set;}
        public string Buy {get;set;}="";
        public string[] Roles {get;set;}=Array.Empty<string>();
        public int Waits {get;set;}
        public int FlashLinks {get;set;}
        public int Supports {get;set;}
        public int Replacements {get;set;}
        public List<string> Changes {get;set;}=new();
    }
    private sealed record Recap(int Round,int Winner,string Plant,byte Side,SideReport T,SideReport Ct);
    private string matchId=Guid.NewGuid().ToString("N");
    private float nextHeartbeat,liveStartedAt=float.PositiveInfinity;
    private readonly Dictionary<byte,SideReport> board=new();
    private readonly List<Recap> recaps=new();
    private bool reportDirty;
    private int reportedRound;
    private string? lastIoError;
    private static readonly JsonSerializerOptions webJson=new(JsonSerializerDefaults.Web);
    private SideReport Book(byte side) {
        if(!board.TryGetValue(side,out var line))board[side]=line=new(){Side=side};
        return line;
    }
    private void BeginReport() {
        board.Clear();openingBuy.Clear();
        liveStartedAt=float.PositiveInfinity;
        reportedRound=roundNumberAtStart;
        if(reportedRound==0)return;
        if(reportedRound==1){recaps.Clear();matchId=Guid.NewGuid().ToString("N");}
        nextHeartbeat=0;
        foreach(byte side in new byte[]{2,3}){
            var line=Book(side);
            if(!iglConfig.Enabled){line.ModelState="off";line.Description="模型已关闭";}
        }
        reportDirty=true;
    }
    private void ConcludeReport(int winner) {
        if(reportedRound<=0 || winner is not (2 or 3) || Rules()?.WarmupPeriod!=false)return;
        recaps.RemoveAll(r=>r.Round>=reportedRound);
        // A late cancellation, post-round task or side switch must not alter history.
        foreach(var side in inFlight.Keys.ToArray())StopQuery(side,"回合结束");
        SideReport End(byte side) {
            var line=Book(side);
            return line with { Changes=new(line.Changes) };
        }
        recaps.Add(new(reportedRound,winner,iglRoundPlantSite,FindHumanTeam()??0,End(2),End(3)));
        if(recaps.Count>30)recaps.RemoveAt(0);
        PublishReport(true);
    }
    private void PublishReport(bool completed=false) {
        if(reportedRound<=0 || !ReferenceEquals(this,activeInstance))return;
        if(snapshots.Error is {} error && error!=lastIoError){
            Logger.LogWarning("Local report write failed {Reason}",error);lastIoError=error;
        }
        // Never disclose a live opponent plan through the desktop panel.
        byte me=FindHumanTeam()??0;
        var shown=board.Values.Where(v=>completed || v.Side==me).OrderBy(v=>v.Side).ToArray();
        nextHeartbeat=Server.CurrentTime+8f;
        var body=new {version=1,matchId,updated=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),map=Server.MapName,
            round=reportedRound,completed,side=me,rows=shown,history=recaps};
        snapshots.Submit(Path.Combine(ModuleDirectory,"match_report.json"),JsonSerializer.SerializeToUtf8Bytes(body,webJson));
        reportDirty=false;
    }
    private void Track(byte side,string from,string order,string why,int count,bool opening=false) {
        var line=Book(side);
        if(opening && line.Opening.Length==0) {
            line.Opening=order;line.OpeningSource=from;line.OpeningWhy=why;
            line.OpeningRoles=line.Roles;line.OpeningMs=line.Latency;line.SuggestedOpening=line.Proposed;
            line.Buy=openingBuy.GetValueOrDefault(side,"");
        }
        line.Source=from;line.Current=order;line.Why=why;line.Assigned=count;
        Note(side,from,order,why);
        if(count>0)OrderPrompt(side,order,why,opening && from!="玩家",from=="玩家");
    }
    private void Note(byte side,string from,string order,string why) {
        var line=Book(side);
        float second=Rules()?.FreezePeriod!=false || !float.IsFinite(liveStartedAt)?0:Math.Max(0,Server.CurrentTime-liveStartedAt);
        if(line.Changes.Count>=10)line.Changes.RemoveAt(0);
        line.Changes.Add($"{second:F0}s · {from} · {order} · {why}");
        reportDirty=true;
    }
    private void TrackManual(byte side,Order order,int n) {
        Track(side,"玩家",Title(order),"手动指挥",n,Book(side).Opening.Length==0);
    }
    private void CountTeamAction(byte side,string what) {
        var b=Book(side);
        switch(what){
            case "wait":b.Waits++;break;
            case "flash":b.FlashLinks++;break;
            case "assist":b.Supports++;break;
            case "replace":b.Replacements++;break;
        }
        reportDirty=true;
    }
    private static void TeamMessage(byte side,string line) {
        foreach(var p in Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller"))
            if(p.IsValid && !p.IsBot && !p.IsHLTV && p.TeamNum==side)p.PrintToChat(line);
    }
}
