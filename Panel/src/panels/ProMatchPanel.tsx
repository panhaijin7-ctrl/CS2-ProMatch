import { useEffect, useState } from "react";
import { invoke } from "@tauri-apps/api/core";
import { Cpu, ExternalLink, Play, Sparkles } from "lucide-react";
import { useStore } from "../state/store";
import { useT, type I18nKey } from "../i18n";
import Card from "../components/Card";
import Toggle from "../components/Toggle";
import { useToast } from "../components/Toast";
import MatchReport from "./MatchReport";
import "./ProMatchPanel.css";

type Role = "awp" | "entry" | "lurk" | "support" | "rifle";
type Player = { name: string; role: Role; detail: string; strength?: number | null };
type Team = { id: string; name: string; shortName: string; competition: string; asOf: string; strength: number; mapRecords?: Record<string, { wins: number; losses: number }>; players: Player[] };
type Selection = { enabled: boolean; home: string; away: string; map: string; replacePlayer?: string };
type Setup = { teams: Team[]; selection: Selection; maps: string[] };
type LocalIglStatus = {
  enabled: boolean;
  running: boolean;
  strata_running: boolean;
  ollama_running: boolean;
  ollama_7b_loaded: boolean;
  preset: string;
  model: string;
};
const MAP_NAMES: Record<string, string> = { de_dust2: "Dust II", de_mirage: "Mirage", de_inferno: "Inferno", de_nuke: "Nuke", de_ancient: "Ancient", de_anubis: "Anubis", de_cache: "Cache" };
const ROLE_KEYS: Record<Role, I18nKey> = { awp: "match.awp", entry: "match.entry", lurk: "match.lurk", support: "match.support", rifle: "match.rifle" };

function homeSeat(players: Player[]) {
  for (const role of ["rifle", "lurk", "support", "entry", "awp"]) {
    for (let index = players.length - 1; index >= 0; index--) {
      if (players[index].role === role) return index;
    }
  }
  return -1;
}

const MAP_NAMES_ZH: Record<string, string> = { de_dust2: "沙漠 II", de_mirage: "荒漠迷城", de_inferno: "炼狱小镇", de_nuke: "核子危机", de_ancient: "远古遗迹", de_anubis: "阿努比斯", de_cache: "死城之谜" };

export default function ProMatchPanel({ onEnabledChange }: { onEnabledChange: (enabled: boolean) => void }) {
  const { csgoPath, config, reportError } = useStore();
  const t = useT();
  const toast = useToast();
  const [setup, setSetup] = useState<Setup | null>(null);
  const [error, setError] = useState(false);
  const [busy, setBusy] = useState(false);
  const [refresh, setRefresh] = useState(0);
  const [igl, setIgl] = useState<LocalIglStatus | null>(null);
  const [iglBusy, setIglBusy] = useState(false);

  function refreshIgl() {
    if (!csgoPath) return;
    invoke<LocalIglStatus>("get_local_igl_status", { csgo: csgoPath })
      .then(v => setIgl(v))
      .catch(() => {});
  }

  useEffect(() => {
    refreshIgl();
    const timer = setInterval(refreshIgl, 5000);
    return () => clearInterval(timer);
  }, [csgoPath]);

  async function switchIglPreset(preset: string) {
    if (!csgoPath || iglBusy) return;
    setIglBusy(true);
    try {
      const next = await invoke<LocalIglStatus>("set_local_igl_preset", { csgo: csgoPath, preset });
      setIgl(next);
      const label = preset === "strata_qwen4" ? "旗舰 35B 千问 4" : preset === "ollama_7b" ? "轻载 7B (Ollama)" : "纯 C# 规则";
      toast.show(`已切换 AI 大脑：${label}（下回合自动热生效）`);
    } catch (e) { reportError(e); }
    finally { setIglBusy(false); }
  }

  async function toggleStrata(on: boolean) {
    if (iglBusy) return;
    setIglBusy(true);
    try {
      const msg = await invoke<string>("toggle_strata_engine", { on });
      toast.show(msg);
      setTimeout(refreshIgl, 2500);
      setTimeout(refreshIgl, 7000);
    } catch (e) { reportError(e); }
    finally { setIglBusy(false); }
  }

  async function toggleOllama7b(on: boolean) {
    if (!csgoPath || iglBusy) return;
    setIglBusy(true);
    try {
      toast.show(on ? "正在加载 7B 模型，请稍候…" : "正在卸载 7B 模型…");
      const message = await invoke<string>("toggle_ollama_7b", { csgo: csgoPath, on });
      toast.show(message);
      refreshIgl();
    } catch (e) { reportError(e); refreshIgl(); }
    finally { setIglBusy(false); }
  }

  async function openWorkbench() {
    try { await invoke("open_prompt_forge"); }
    catch (e) { reportError(e); }
  }
  useEffect(() => {
    let active = true;
    setSetup(null); setError(false);
    if (csgoPath) invoke<Setup>("get_pro_match", { csgo: csgoPath })
      .then(value => { if (active) setSetup(value); })
      .catch(() => { if (active) setError(true); });
    return () => { active = false; };
  }, [csgoPath, refresh]);
  useEffect(() => { onEnabledChange(setup?.selection.enabled ?? false); }, [setup?.selection.enabled, onEnabledChange]);

  async function save(selection: Selection) {
    if (!setup || busy) return;
    setBusy(true);
    try {
      const saved = await invoke<Selection>("save_pro_match", { csgo: csgoPath, selection });
      setSetup({ ...setup, selection: saved });
    } catch (e) { reportError(e); }
    finally { setBusy(false); }
  }

  async function launch() {
    setBusy(true);
    try { await invoke("launch_full_match"); toast.show(t("mode.launching")); }
    catch (e) { reportError(e); }
    finally { setBusy(false); }
  }

  if (!csgoPath) return null;
  const selection = setup?.selection;
  const home = setup?.teams.find(team => team.id === selection?.home);
  function teamField(side: "home" | "away") {
    if (!setup || !selection) return null;
    const other = side === "home" ? "away" : "home";
    const team = setup.teams.find(x => x.id === selection[side]);
    if (!team) return null;
    const chosen = team.players.findIndex(player => player.name === selection.replacePlayer);
    const seat = side === "home" ? (chosen >= 0 ? chosen : homeSeat(team.players)) : -1;
    const record = team.mapRecords?.[selection.map];
    return <div className="pro-match__team">
      <label className="pro-match__field">
        <span className="pro-match__field-label">{t(side === "home" ? "match.home" : "match.away")}</span>
        <div className="pro-match__select-wrap">
          <select disabled={busy} value={team.id} onChange={e => {
            const id = e.target.value;
            const next = { ...selection, [side]: id, [other]: id === selection[other] ? selection[side] : selection[other] };
            if (next.home !== selection.home && !setup.teams.find(team => team.id === next.home)?.players.some(player => player.name === next.replacePlayer)) {
              delete next.replacePlayer;
            }
            void save(next);
          }}>
            {(["major", "extra"] as const).map(group =>
              <optgroup key={group} label={t(group === "major" ? "match.major" : "match.extra")}>
                {setup.teams.filter(team => group === "extra" ? team.competition === "extra" : team.competition !== "extra")
                  .map(team => <option key={team.id} value={team.id}>{team.name}</option>)}
              </optgroup>
            )}
          </select>
        </div>
      </label>
      <div className="pro-match__meta">
        <span className="pro-match__pill">{t("match.strength", { strength: team.strength })}</span>
        {record && <span className="pro-match__meta-text">
          {t(team.competition === "extra" ? "match.beijingSample" : "match.majorSample")} · {MAP_NAMES[selection.map]} · {record.wins + record.losses > 0 ? t("match.record", record) : t("match.unplayed")}
        </span>}
      </div>
      <ul className="pro-match__lineup">
        {team.players.map((player, index) => {
          const label = ROLE_KEYS[player.role] ? t(ROLE_KEYS[player.role]) : player.role;
          const detail = player.detail?.split("·").map(part => part.trim()).filter(part =>
            part && part !== label && part.toLowerCase() !== player.role && !(label === "辅助" && part === "支援")).join(" · ");
          return <li key={player.name} className={index === seat ? "is-you" : ""}>
          <div className="pro-match__player-main">
            <strong>{player.name}</strong>
            {index === seat && <span className="pro-match__seat">{t("match.you")}</span>}
            <small className="pro-match__rating">{player.strength ?? team.strength}</small>
          </div>
          <span className="pro-match__role">{label}{detail && <small> · {detail}</small>}</span>
        </li>;})}
      </ul>
    </div>;
  }

  return <Card title={t("match.title")}>
    {!setup || !selection ? <div className="pro-match__message">{error ? <>
      {t("match.unavailable")} <button className="lg-pill" onClick={() => setRefresh(n => n + 1)}>{t("ctx.refresh")}</button>
    </> : t("st.checking")}</div> :
    <div className="pro-match">
      <div className="pro-match__toggle-bar">
        <div className="pro-match__toggle-copy">
          <Sparkles size={16} className="pro-match__accent-icon" />
          <span>{t("match.enable")}</span>
        </div>
        <Toggle
          checked={selection.enabled}
          disabled={busy}
          ariaLabel={t("match.enable")}
          onChange={next => void save({ ...selection, enabled: next })}
        />
      </div>

      {selection.enabled && <div className="pro-match__sides">{teamField("home")}{teamField("away")}</div>}

      {selection.enabled && home && <label className="pro-match__field">
        <span className="pro-match__field-label">{t("match.replacePlayer")}</span>
        <div className="pro-match__select-wrap">
          <select disabled={busy} value={selection.replacePlayer ?? ""} onChange={e => void save({ ...selection, replacePlayer: e.target.value || undefined })}>
            <option value="">{t("match.autoSeat", { name: home.players[homeSeat(home.players)]?.name ?? "—" })}</option>
            {home.players.map(player => <option key={player.name} value={player.name}>{player.name}</option>)}
          </select>
        </div>
        <small className="pro-match__help">{t("match.seatHelp")}</small>
      </label>}

      {igl && <div className="pro-match__igl-panel">
        <div className="pro-match__igl-bar">
          <div className="pro-match__igl-left">
            <div className="pro-match__igl-info">
              <div className="pro-match__igl-title">
                <Cpu size={14} />
                <strong>本地 AI 战术大脑</strong>
                <code>{igl.preset === "rules_only" ? "纯规则" : igl.model}</code>
              </div>
              <span className={`pro-match__igl-status ${igl.running ? "is-live" : ""}`}>
                <i className="pro-match__status-dot" />
                {igl.preset === "rules_only" ? "当前使用 C# 战术" :
                 igl.preset === "ollama_7b" ? (igl.ollama_7b_loaded ? "7B 已加载" : "7B 未加载") :
                 igl.preset === "strata_qwen4" ? (igl.strata_running ? "35B 在线" : "35B 未启动") :
                 (igl.running ? "引擎在线" : "引擎未启动")}
              </span>
            </div>
          </div>

          <div className="pro-match__igl-presets" role="group" aria-label="AI 指挥模式">
            {([
              ["strata_qwen4", "旗舰 35B"],
              ["ollama_7b", "轻载 7B"],
              ["rules_only", "纯规则"],
            ] as const).map(([id, label]) => (
              <button
                key={id}
                type="button"
                className={`pro-match__preset-btn ${igl.preset === id ? "is-active" : ""}`}
                disabled={iglBusy}
                onClick={() => void switchIglPreset(id)}
              >
                {label}
              </button>
            ))}
          </div>
        </div>

        <div className="pro-match__igl-engine-row">
          <div className="pro-match__igl-engine-toggle">
            <Toggle
              checked={igl.strata_running}
              disabled={iglBusy}
              ariaLabel="千问 4 35B 本地引擎电源开关"
              onChange={next => void toggleStrata(next)}
            />
            <span>
              千问 4 35B 引擎开关（<code>:18080</code> · {igl.strata_running ? "运行中" : "已停止"}）
            </span>
          </div>
          <div className="pro-match__igl-engine-toggle">
            <Toggle checked={igl.ollama_7b_loaded} disabled={iglBusy}
              ariaLabel="千问 7B 模型开关" onChange={next => void toggleOllama7b(next)} />
            <span>千问 7B 模型（{igl.ollama_7b_loaded ? "已加载" : "未加载"}）</span>
          </div>
          <button type="button" className="lg-pill lg-pill--sm" onClick={() => void openWorkbench()}>
            <span>打开千问工作台</span>
            <ExternalLink size={12} />
          </button>
        </div>
      </div>}

      <div className="pro-match__actions">
        <label className="pro-match__field">
          <span className="pro-match__field-label">{t("match.map")}</span>
          <div className="pro-match__select-wrap">
            <select value={selection.map} disabled={busy} onChange={e => void save({ ...selection, map: e.target.value })}>
              {setup.maps.map(id => <option key={id} value={id}>{config?.language === "schinese" ? MAP_NAMES_ZH[id] + " · " : ""}{MAP_NAMES[id] ?? id}</option>)}
            </select>
          </div>
        </label>
        <button className="mode__launch" onClick={() => void launch()} disabled={busy}>
          <Play size={15} fill="currentColor" />
          <span>{t("match.start")}</span>
        </button>
      </div>

      <MatchReport key={csgoPath} csgo={csgoPath} names={MAP_NAMES_ZH} />
    </div>}
  </Card>;
}
