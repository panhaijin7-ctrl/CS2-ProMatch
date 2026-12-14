using System;
using System.Linq;
using System.Collections.Generic;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;

public sealed partial class MatchCalls
{
    // One writer per player for the existing CS2 center event. The command
    // menu never shares a frame with a prompt. No new binds or client overlay.
    private sealed record Prompt(uint Owner,byte Side,int Level,string Html,float Began,float Until);
    private readonly Dictionary<int,Prompt> prompts=new();
    private readonly HashSet<uint> promptMuted=new();
    private static string ShortHud(string? value,int limit) {
        if(string.IsNullOrEmpty(value))return "";
        var s=new string(value.Where(c=>!char.IsControl(c) && c!='<' && c!='>' && c!='&').ToArray()).Trim();
        if(s.Length<=limit)return s;
        int end=char.IsHighSurrogate(s[limit-1])?limit-1:limit;
        return s[..end]+"…";
    }
    private static string PromptMarkup(string top,string text,int level) {
        var tint=level>=4?"#FFD078":level>=3?"#90E7CF":"#BBD8FF";
        return $"<font color='#cbced6'>{ShortHud(top,19)}</font><br><b><font color='{tint}'>{ShortHud(text,23)}</font></b>";
    }
    private static bool AllowPrompt(int oldRank,int rank,float age,bool duplicate) =>
        age>=3f || !duplicate && (rank>oldRank || rank==oldRank && age>=1.12f);
    private static bool MayPaint(bool menu,bool muted,bool alive,bool teamMatches,float remaining) =>
        !menu && !muted && alive && teamMatches && remaining>0 && remaining<=3.01f;
    private void SetTeamHud(CCSPlayerController? player,string option) {
        if(player is not {IsValid:true,IsBot:false,IsHLTV:false})return;
        uint id=player.EntityHandle.Raw;
        bool on=option=="on" || option!="off" && promptMuted.Contains(id);
        if(on)promptMuted.Remove(id);else promptMuted.Add(id);
        if(!on && prompts.Remove(player.Slot) && !menus.ContainsKey(player.Slot))player.PrintToCenterHtml(" ",1);
        player.PrintToChat(on?"[队内提示] 已开启，关键时刻显示 3 秒。":"[队内提示] 已关闭。输入 !teamhud 恢复。");
    }
    private void PromptTo(CCSPlayerController p,string top,string line,int level) {
        if(betweenRounds || p is not {IsValid:true,IsBot:false,IsHLTV:false,PawnIsAlive:true} ||
           p.TeamNum is not (2 or 3) || promptMuted.Contains(p.EntityHandle.Raw) ||
           menus.ContainsKey(p.Slot) || string.IsNullOrWhiteSpace(line))return;
        float now=Server.CurrentTime;
        var html=PromptMarkup(top,line,level);
        if(prompts.TryGetValue(p.Slot,out var old) && old.Owner==p.EntityHandle.Raw && old.Side==p.TeamNum &&
           !AllowPrompt(old.Level,level,now-old.Began,html==old.Html))return;
        prompts[p.Slot]=new(p.EntityHandle.Raw,p.TeamNum,level,html,now,now+3f);
    }
    private void TeamPrompt(byte side,string top,string message,int level) {
        if(betweenRounds || side is not (2 or 3))return;
        foreach(var p in Utilities.GetPlayers())if(p.IsValid && !p.IsBot && p.TeamNum==side)
            PromptTo(p,top,message,level);
    }
    private void OrderPrompt(byte side,string order,string reason,bool opening,bool manual) {
        if(betweenRounds || order.Length==0 || order=="未接令")return;
        foreach(var p in Utilities.GetPlayers()){
            if(!p.IsValid || p.IsBot || p.TeamNum!=side || !p.PawnIsAlive)continue;
            string cue=reason;
            if(opening) {
                cue=side==2 && CarriesC4(p)?"你带包，跟第二身位":
                    ProRole(p.Slot) switch {
                       "entry" when side==2=>"你打前手，留意队友闪光",
                       "support"=>"你打支援，注意队友位置",
                       "lurk" when side==2=>"你走侧翼，留意转点",
                       "awp"=>"你负责远点，留意转点",
                       _=>side==2?"留好跟进距离，等队友信号":"分区防守，确认后再补位"
                    };
            }
            // A confirmed change must replace the sight report that caused
            // it, even inside the anti-flicker window. There is still one HUD.
            bool urgentCall=!opening && (order is "执行 A" or "执行 B" or "支援 A" or "支援 B");
            PromptTo(p,(side==2?"T":"CT")+"  ·  "+order,cue,urgentCall?5:manual?4:opening?2:3);
        }
    }
    private void TickPrompts() {
        if(prompts.Count==0)return;
        float now=Server.CurrentTime;
        foreach(var (slot,hint) in prompts) {
            var p=Utilities.GetPlayerFromSlot(slot);
            if(p is not {IsValid:true,IsBot:false,IsHLTV:false} || p.EntityHandle.Raw!=hint.Owner) {
                prompts.Remove(slot);continue;
            }
            bool menu=menus.ContainsKey(slot);
            if(betweenRounds || !MayPaint(menu,promptMuted.Contains(hint.Owner),p.PawnIsAlive,p.TeamNum==hint.Side,hint.Until-now)){
                prompts.Remove(slot);
                if(!menu)p.PrintToCenterHtml(" ",1);
                continue;
            }
            p.PrintToCenterHtml(hint.Html);
        }
    }
}
