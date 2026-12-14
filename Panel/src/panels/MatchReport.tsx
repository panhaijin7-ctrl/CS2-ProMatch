import { useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { ChartNoAxesCombined, ChevronDown } from "lucide-react";
import "./MatchReport.css";

type Row = {
  side: 2 | 3;
  team: string;
  opening: string;
  openingSource: string;
  openingWhy: string;
  suggestedOpening?: string;
  openingMs: number;
  openingRoles: string[];
  current: string;
  source: string;
  why: string;
  description: string;
  modelState: string;
  model: string;
  proposed: string;
  latency: number;
  buy: string;
  inventory: string;
  assigned: number;
  roles: string[];
  waits: number;
  flashLinks: number;
  supports: number;
  replacements: number;
  changes: string[];
};
type Past = { round: number; winner: 2 | 3; plant: string; side: number; t: Row; ct: Row };
type Report = {
  matchId: string; updated: number; map: string; round: number; completed: boolean;
  side: number; rows: Row[]; history: Past[];
};
type Props = { csgo: string; names: Record<string, string> };
const textList = (v: unknown) => Array.isArray(v) && v.every(s => typeof s === "string");
const validRow = (v: Row) => v && (v.side === 2 || v.side === 3) &&
  textList(v.changes) && textList(v.roles) && textList(v.openingRoles) &&
  [v.team, v.opening, v.openingSource, v.current, v.source, v.why, v.model, v.modelState,
    v.proposed, v.description, v.buy, v.inventory, v.openingWhy].every(x => typeof x === "string") &&
  [v.waits, v.flashLinks, v.supports, v.replacements, v.assigned, v.openingMs, v.latency].every(Number.isFinite);
function validate(r: Report) {
  if (!r || typeof r.matchId !== "string" || typeof r.map !== "string" || !Number.isFinite(r.updated) ||
      !Number.isInteger(r.round) || typeof r.completed !== "boolean" ||
      !Array.isArray(r.rows) || !r.rows.every(validRow) || !Array.isArray(r.history) ||
      !r.history.every(p => p && Number.isInteger(p.round) && p.t?.side === 2 && p.ct?.side === 3 &&
        validRow(p.t) && validRow(p.ct) && [2, 3].includes(p.winner))) {
    throw Error("invalid report");
  }
  return r;
}

function TeamReview({ row, won, self }: { row: Row; won: boolean; self: boolean }) {
  const side = row.side === 2 ? "T" : "CT";
  const changed = row.current && row.current !== row.opening;
  const showModel = row.model && row.modelState !== "off" && row.modelState !== "idle" &&
    (row.proposed !== row.suggestedOpening || row.latency !== row.openingMs || row.modelState === "pending");
  const roles = row.openingRoles.length ? row.openingRoles : row.roles;
  const modelStatus: Record<string, string> = {
    adopted: "已采用", adjusted: "已调整", retained: "沿用原计划", cancelled: "请求取消",
    stale: "建议过期", timeout: "超时", offline: "未连接", malformed: "回复不可用",
    invalid: "建议不可用", pending: "等待回复", suggested: "等待确认",
  };
  return <article className={"review-team review-team--" + side}>
    <div className="review-team__head">
      <b>{side}</b><strong>{row.team || (row.side === 2 ? "进攻方" : "防守方")}{self ? " · 己方" : ""}</strong>
      {won && <span className="review-team__won">获胜</span>}
      {row.buy && <span className="review-team__buy">{row.buy}</span>}
    </div>
    <h4>{row.opening || row.current || "等待开局指令"}</h4>
    {row.openingSource && <p>开局指挥 · <strong>{row.openingSource}</strong>
      {row.openingMs >= 0 && row.openingSource === row.model ? " · " + row.openingMs + " ms" : ""}</p>}
    {typeof row.suggestedOpening === "string" && row.suggestedOpening && row.suggestedOpening !== row.opening &&
      <p>开局建议 · {row.model} · {row.suggestedOpening}{row.openingMs >= 0 ? " · " + row.openingMs + " ms" : ""}</p>}
    {row.inventory && <p>{row.inventory}</p>}
    {roles.length > 0 && <div className="review-team__roster" aria-label={row.openingRoles.length ? "开局分工" : "最近分工"}>
      {roles.map((r, i) => <span key={i}>{r}</span>)}
    </div>}
    {changed && <p className="review-team__change"><strong>{row.current}</strong> · {row.why}</p>}
    <div className="review-team__stats">
      {[["等队友", row.waits], ["接闪", row.flashLinks], ["支援", row.supports], ["补位", row.replacements]].map(([name, count]) =>
        <div key={name}><strong>{count}</strong><span>{name}</span></div>)}
    </div>
    {showModel && <p className="review-team__model">模型动态 · {row.model}
      {row.proposed && " · " + row.proposed} · {modelStatus[row.modelState] || row.description}
      {row.latency >= 0 && row.modelState !== "cancelled" && " · " + row.latency + " ms"}</p>}
    {row.changes.length > 0 && <ol className="review-team__timeline">
      {row.changes.map((line, i) => {
        const split = line.indexOf(" · ");
        return <li key={i}><time>{split > 0 ? line.slice(0, split) : "—"}</time>
          <span>{split > 0 ? line.slice(split + 3) : line}</span></li>;
      })}
    </ol>}
  </article>;
}

function Rounds({ report, fresh }: { report: Report; fresh: boolean }) {
  const [selection, select] = useState<number | null>(null);
  const latest = !report.completed;
  const history = report.history.filter(p => p.round < report.round || (!latest && p.round === report.round));
  const past = history.find(p => p.round === selection) ?? (latest ? undefined : history[history.length - 1]);
  const side = past?.side ?? report.side;
  const rows = past ? [past.t, past.ct] : report.rows.filter(r => r.side === side);
  const round = past?.round ?? report.round;
  return <div className="review-body">
    <div className="review-controls">
      <label>
        <span className="review-label">查看</span>
        <select aria-label="回合记录" value={selection === null || !past ? "" : past.round}
          onChange={e => select(e.target.value ? Number(e.target.value) : null)}>
          <option value="">跟随最新回合</option>
          {[...history].reverse().map(p => <option value={p.round} key={p.round}>
            第 {p.round} 回合 · {p.winner === 2 ? "T" : "CT"} 胜{p.plant === "A" || p.plant === "B" ? " · " + p.plant + " 下包" : ""}
          </option>)}
        </select>
      </label>
      <span>第 {round} 回合 · {past ? "已结束" : fresh ? "仅显示己方" : "上次记录"}</span>
    </div>
    {rows.length > 0 ? <div className="review-sides">
      {rows.map(row => <TeamReview key={row.side} row={row} won={past?.winner === row.side} self={row.side === side} />)}
    </div> : <p className="review-empty">暂时没有己方记录。回合结束后可以查看双方分工。</p>}
    <p className="review-note">配合次数按插件发出的指令统计。时间轴保留最近十次指挥变化。</p>
  </div>;
}

export default function MatchReport({ csgo, names }: Props) {
  const [info, setInfo] = useState<Report | null>(null);
  const [failed, setFailed] = useState(false);
  const [now, setNow] = useState(Date.now());
  useEffect(() => {
    let gone = false, reading = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    async function poll() {
      if (gone || reading || document.hidden) return;
      clearTimeout(timer);
      reading = true;
      let pause = 8000;
      try {
        const data = await invoke<Report | null>("get_match_report", { csgo });
        if (gone) return;
        const next = data ? validate(data) : null;
        if (next && Date.now() - next.updated < 25000) pause = 3000;
        setInfo(next);
        setFailed(false);
      } catch {
        if (!gone) { setInfo(null); setFailed(true); }
      } finally {
        reading = false;
        if (!gone) { setNow(Date.now()); timer = setTimeout(poll, pause); }
      }
    }
    void poll();
    document.addEventListener("visibilitychange", poll);
    return () => { gone = true; clearTimeout(timer); document.removeEventListener("visibilitychange", poll); };
  }, [csgo]);
  const fresh = !!info && now >= info.updated - 1000 && now - info.updated < 15500;
  return <details className="match-review">
    <summary>
      <ChartNoAxesCombined size={17} aria-hidden />
      <strong>回合复盘</strong>
      {info ? <>
        <span>{names[info.map] || info.map} · 最新第 {info.round} 回合</span>
        <span className="review-stamp">{!info.completed && fresh ? "己方动态" : info.completed ? "回合已结束" : "上次记录"} · {new Date(info.updated).toLocaleString("zh-CN", { month:"numeric", day:"numeric", hour:"2-digit", minute:"2-digit" })}</span>
      </> : <span>{failed ? "记录暂时不可用" : "开局后自动记录"}</span>}
      <ChevronDown size={16} aria-hidden />
    </summary>
    {info ? <Rounds key={info.matchId} report={info} fresh={fresh} /> :
      <p className="review-empty">{failed ? "下次刷新时会自动重试。" : "从这里启动整局人机。回合中看己方，结束后可对照双方开局、分工与改令。"}</p>}
  </details>;
}
