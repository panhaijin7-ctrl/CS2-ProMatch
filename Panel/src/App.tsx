import { useEffect, useState } from "react";
import { openUrl } from "@tauri-apps/plugin-opener";
import {
  BookOpen,
  Boxes,
  Command,
  Crosshair,
  ExternalLink,
  LayoutDashboard,
  Settings2,
  SlidersHorizontal,
  type LucideIcon,
} from "lucide-react";
import TitleBar from "./components/TitleBar";
import StatusBar from "./components/StatusBar";
import ErrorModal from "./components/ErrorModal";
import ProMatchPanel from "./panels/ProMatchPanel";
import ModeCard from "./panels/ModeCard";
import DifficultyCard from "./panels/DifficultyCard";
import PresetsPanel from "./panels/PresetsPanel";
import BotItemsPanel from "./panels/BotItemsPanel";
import CommandsPanel from "./panels/CommandsPanel";
import WeaponPresetsPanel from "./panels/WeaponPresetsPanel";
import SettingsView from "./panels/settings/SettingsView";
import FirstRunLanguages from "./panels/settings/FirstRunLanguages";
import { useStore } from "./state/store";
import { useT, type I18nKey } from "./i18n";
import proMatchLogo from "./assets/promatch.png";
import "./App.css";

type View = "main" | "settings" | "presets" | "botItems" | "commands" | "weaponPresets";

const VIEWS: View[] = ["main", "settings", "presets", "botItems", "commands", "weaponPresets"];
const VIEW_KEY = "cs2bi.view";
const TUTORIAL_URL = "https://www.xiaoheihe.cn/app/bbs/link/ae2271904052";

export default function App() {
  const { error, clearError, ready, config, reportError } = useStore();
  const t = useT();
  const [usesProTeams, setUsesProTeams] = useState(false);
  // Remember the open view within a session (survives a webview reload), while a
  // fresh launch still starts on the main screen — sessionStorage clears on close.
  const [view, setView] = useState<View>(() => {
    const saved = sessionStorage.getItem(VIEW_KEY) as View | null;
    return saved && VIEWS.includes(saved) ? saved : "main";
  });
  useEffect(() => {
    sessionStorage.setItem(VIEW_KEY, view);
  }, [view]);
  const firstRun = ready && !!config && !config.first_run_done;

  const openTutorial = async () => {
    try {
      await openUrl(TUTORIAL_URL);
    } catch (error) {
      reportError(error);
    }
  };

  const NAV: { view: View; key: I18nKey; icon: LucideIcon }[] = [
    { view: "main", key: "nav.overview", icon: LayoutDashboard },
    { view: "presets", key: "pre.title", icon: SlidersHorizontal },
    { view: "botItems", key: "bi.title", icon: Boxes },
    { view: "commands", key: "cmd.title", icon: Command },
    { view: "weaponPresets", key: "weapons.title", icon: Crosshair },
    { view: "settings", key: "set.title", icon: Settings2 },
  ];

  return (
    <div className="shell">
      <TitleBar
        showSettings
        onSettings={() => setView((v) => (v === "settings" ? "main" : "settings"))}
      />

      <div className="shell__frame">
        <aside className="sidebar">
          <div className="sidebar__brand">
            <img className="sidebar__mark" src={proMatchLogo} alt="" aria-hidden="true" />
            <span className="sidebar__brand-copy">
              <strong>CS2BotImprover</strong>
              <small>PLUS</small>
            </span>
          </div>

          <span className="sidebar__label">{t("nav.workspace")}</span>
          <nav className="sidebar__nav" aria-label={t("nav.workspace")}>
            {NAV.map(({ view: target, key, icon: Icon }) => (
              <button
                key={target}
                className={`sidebar__item ${view === target ? "is-active" : ""}`}
                onClick={() => setView(target)}
                aria-current={view === target ? "page" : undefined}
              >
                <Icon size={18} strokeWidth={1.9} />
                <span>{t(key)}</span>
              </button>
            ))}
          </nav>

          <div className="sidebar__footer">
            <span>PLUS</span>
            <small>v1.4.2.1</small>
          </div>
        </aside>

        <main className="workspace">
          {view === "settings" ? (
            <SettingsView />
          ) : view === "presets" ? (
            <PresetsPanel />
          ) : view === "botItems" ? (
            <BotItemsPanel />
          ) : view === "commands" ? (
            <CommandsPanel />
          ) : view === "weaponPresets" ? (
            <WeaponPresetsPanel />
          ) : (
            <div className="dashboard">
              <header className="workspace__head">
                <span className="workspace__eyebrow">PLUS</span>
                <h1>{t("nav.overview")}</h1>
              </header>
              <StatusBar />
              <ProMatchPanel onEnabledChange={setUsesProTeams} />
              <div className="dashboard__controls">
                <ModeCard />
                {!usesProTeams && <DifficultyCard />}
              </div>
              <button className="tutorial-card glass" onClick={openTutorial}>
                <span className="tutorial-card__icon" aria-hidden="true">
                  <BookOpen size={22} strokeWidth={1.8} />
                </span>
                <span className="tutorial-card__body">
                  <small>{t("overview.tutorialEyebrow")}</small>
                  <strong>{t("overview.tutorialTitle")}</strong>
                  <span>{t("overview.tutorialDesc")}</span>
                </span>
                <span className="tutorial-card__action">
                  {t("overview.tutorialAction")}
                  <ExternalLink size={16} strokeWidth={1.9} />
                </span>
              </button>
            </div>
          )}
        </main>
      </div>

      <ErrorModal error={error} onClose={clearError} />
      {firstRun && <FirstRunLanguages />}
    </div>
  );
}
