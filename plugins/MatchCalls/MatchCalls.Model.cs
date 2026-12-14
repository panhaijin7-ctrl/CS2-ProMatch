using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using Microsoft.Extensions.Logging;

public sealed partial class MatchCalls
{
    private sealed record ModelReply(string? Plan,string Status,string Detail);
    private sealed record ModelRequest(Receipt Stamp,string Caller,bool Mid,float At,int Alive,
        string Endpoint,string Model,string Instructions,Brief Prompt,CancellationTokenSource Deadline);
    private readonly Dictionary<byte,ModelRequest> inFlight=new();

    private void StopQuery(byte side,string why) {
        if(!inFlight.Remove(side,out var job))return;
        job.Deadline.Cancel();
        var line=Book(side);
        line.ModelState="cancelled";line.Description=why;
        line.Latency=(int)Math.Max(0,(Server.CurrentTime-job.At)*1000);
        reportDirty=true;
    }
    private void Ask(Receipt receipt,byte side,string name,Brief prompt,bool mid) {
        if(inFlight.ContainsKey(side) || !AvailableModel(side))return;
        int limit=Math.Clamp(iglConfig.TimeoutMs,800,mid?3600:8000);
        var request=new ModelRequest(receipt,name,mid,Server.CurrentTime,mid?LivePlayers().Count():0,
            iglConfig.Endpoint,iglConfig.Model,iglSystemPrompt,prompt,new CancellationTokenSource(limit));
        inFlight[side]=request;
        var line=Book(side);line.ModelState="pending";line.Latency=-1;
        line.Proposed="";line.Description="等待建议";line.Model=request.Model;reportDirty=true;
        // No HTTP, JSON decoding or GPU synchronization in a simulation callback.
        _=Task.Run(async ()=>{
            long started=System.Diagnostics.Stopwatch.GetTimestamp();
            ModelReply answer;
            try {answer=await FetchProposal(request).ConfigureAwait(false);}
            catch(OperationCanceledException){answer=new(null,"timeout","模型超时");}
            catch(JsonException){answer=new(null,"malformed","回复格式无效");}
            catch(HttpRequestException){answer=new(null,"offline","模型未连接");}
            catch(Exception ex){answer=new(null,"invalid","回复不可用 "+ex.GetType().Name);}
            int duration=(int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if(ReferenceEquals(activeInstance,this))
                modelResults.Enqueue((request,answer,duration));
            else request.Deadline.Dispose();
        });
    }
    private readonly System.Collections.Concurrent.ConcurrentQueue<(ModelRequest Job,ModelReply Reply,int Ms)> modelResults=new();
    private void CollectReplies(){
        while(modelResults.TryDequeue(out var item)) {
            try {ReceiveProposal(item.Job,item.Reply,item.Ms);}
            finally {item.Job.Deadline.Dispose();}
        }
    }
    private async Task<ModelReply> FetchProposal(ModelRequest job){
        var messages=new[]{
            new{role="system",content=job.Instructions},
            new{role="user",content=job.Prompt.Text}
        };
        // Respect the selected backend. A failed 35B attempt must not wake a disabled 7B model.
        var format=new {
            type="object",required=new[]{"plan"},additionalProperties=false,
            properties=new{plan=new{type="string",@enum=job.Prompt.Choices}}
        };
        object data=job.Endpoint.Contains("/v1/",StringComparison.OrdinalIgnoreCase)
            ?new {model=job.Model,stream=false,max_tokens=64,temperature=.58,top_p=.86,reasoning_effort="off",messages}
            :new {model=job.Model,stream=false,format,think=false,options=new{temperature=.55,num_predict=24},messages};
        var token=job.Deadline.Token;
        using var dataBody=new StringContent(JsonSerializer.Serialize(data),Encoding.UTF8,"application/json");
        using var req=new HttpRequestMessage(HttpMethod.Post,job.Endpoint){Content=dataBody};
        using var resp=await iglHttp.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
        if(!resp.IsSuccessStatusCode)return new(null,"http","模型服务返回 "+(int)resp.StatusCode);
        await using var stream=await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buf=new byte[65536];
        int len=0;
        while(len<buf.Length){
            int n=await stream.ReadAsync(buf.AsMemory(len),token).ConfigureAwait(false);
            if(n==0)break;
            len+=n;
        }
        if(len==0 || len==buf.Length)return new(null,"malformed","回复长度无效");
        using var doc=JsonDocument.Parse(buf.AsMemory(0,len));
        string? text=null;
        var root=doc.RootElement;
        if(root.TryGetProperty("message",out var msg) && msg.TryGetProperty("content",out var c))
            text=c.GetString();
        else if(root.TryGetProperty("choices",out var arr) && arr.GetArrayLength()>0)
            text=arr[0].GetProperty("message").GetProperty("content").GetString();
        if(string.IsNullOrWhiteSpace(text))return new(null,"malformed","没有战术内容");
        int think=text.LastIndexOf("</think>",StringComparison.OrdinalIgnoreCase);
        if(think>=0)text=text[(think+8)..];
        int a=text.IndexOf('{'),b=text.LastIndexOf('}');
        if(a<0||b<=a)return new(null,"malformed","回复缺少战术对象");
        using var proposal=JsonDocument.Parse(text.Substring(a,b-a+1));
        return proposal.RootElement.TryGetProperty("plan",out var field) && field.ValueKind==JsonValueKind.String
            ?new(field.GetString(),"suggested","已收到建议"):new(null,"malformed","没有有效战术名");
    }
    private void ReceiveProposal(ModelRequest job,ModelReply response,int ms) {
        byte side=job.Stamp.Side;
        if(!inFlight.TryGetValue(side,out var requested)||!ReferenceEquals(requested,job))return;
        inFlight.Remove(side);
        if(!ReferenceEquals(activeInstance,this)||!Current(job.Stamp))return;
        var line=Book(side);
        line.Latency=ms;line.ModelState=response.Status;line.Description=response.Detail;reportDirty=true;
        if(response.Plan==null) {
            // A congested model should not receive more calls for the same side
            // this round. The local plan and manual commands remain available.
            if(response.Status is "timeout" or "offline" or "http") {
                iglMidRoundBudget[side]=(2,float.PositiveInfinity);
                line.Description=response.Detail+"，本回合由本地战术接手";
            }
            int failures=modelFailures[side]=Math.Min(4,modelFailures.GetValueOrDefault(side)+1);
            modelRetry[side]=Server.CurrentTime+Math.Min(30f,3*(1<<failures));
            Logger.LogInformation("director unavailable side={Side} state={State} ms={Ms} mid={Mid}",side,response.Status,ms,job.Mid);
            return;
        }
        modelFailures.Remove(side);modelRetry.Remove(side);
        if(!TryParseIglOrder(side,response.Plan,job.Mid,out var order) ||
            !job.Prompt.Choices.Contains(order.ToString(),StringComparer.Ordinal)) {
            line.ModelState="invalid";line.Description="建议不在本次候选范围";
            return;
        }
        line.Proposed=Title(order);
        if(!ProposalCurrent(job.Stamp,job.Mid,job.At,job.Alive) ||
            (!job.Mid && Rules()?.FreezePeriod!=true && !releasingOrders)) {
            line.ModelState="stale";line.Description="局势或指令已改变";return;
        }
        if(!job.Mid){
            iglPendingOrder[side]=order;
            iglPendingCallout[side]=(job.Caller,Title(order));
            return;
        }
        if(side==2 && order is Order.A or Order.B && ActiveTargetSiteForTeam(2)==Destination(order)){
            line.ModelState="retained";line.Description="沿用当前方向";return;
        }
        if(side==2 && order is Order.A or Order.B &&
            (Rules() is not {} rules || !CanRedirect(Destination(order),rules,LivePlayers().ToArray()))) {
            line.ModelState="retained";line.Description="转点依据已不足或带包队员已投入";return;
        }
        if(side==2 && order==Order.Go &&
           (!plans.TryGetValue(2,out var plan) || !CanHurry(plan,ReadBoard(2,Server.CurrentTime),Server.CurrentTime))) {
            line.ModelState="retained";line.Description="队友尚未就位或目标侧出现新情况";return;
        }
        int old=callVersion[side];
        ApplyAiIglOrder(side,order,job.Caller,Title(order),true,true);
        if(old!=callVersion[side]){
            line.ModelState="adopted";line.Description="局中判断生效";
            int count=LivePlayers().Count(v=>v.TeamNum==side && v.IsBot && (assigned.ContainsKey(v.Slot) || Saving(v.Slot) || waitingWave.ContainsKey(v.Slot)));
            Track(side,job.Model,Title(order),"结合新信息改令",count);
        } else {
            line.ModelState="retained";line.Description="没有足够新信息或已进入执行阶段";
        }
    }
    private bool releasingOrders;
}
