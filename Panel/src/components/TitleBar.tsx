import { useState } from "react";
import { getCurrentWindow } from "@tauri-apps/api/window";
import { Minus, Moon, Settings, Sun, X } from "lucide-react";
import { useT } from "../i18n";
import { useStore } from "../state/store";
import { getInitialTheme, setThemeMode, type ThemeMode } from "../lib/glass";
import "./TitleBar.css";

type Props = {
  title?: string;
  onSettings: () => void;
  showSettings?: boolean;
};

export default function TitleBar({ title = "CS2BotImproverPlus", onSettings, showSettings = true }: Props) {
  const appWindow = getCurrentWindow();
  const t = useT();
  const { reportError } = useStore();
  const [theme, setTheme] = useState<ThemeMode>(() => getInitialTheme());

  function toggleTheme() {
    const next: ThemeMode = theme === "dark" ? "light" : "dark";
    setTheme(next);
    setThemeMode(next);
  }

  return (
    <header className="titlebar" data-tauri-drag-region>
      <div className="titlebar__brand" data-tauri-drag-region>
        <span className="titlebar__wordmark" data-tauri-drag-region>
          CS2Bot<strong>Improver</strong>
        </span>
        <span className="titlebar__badge" data-tauri-drag-region>
          PLUS · 1.4.2
        </span>
        {title !== "CS2BotImproverPlus" && (
          <span className="titlebar__sub" data-tauri-drag-region>{title}</span>
        )}
      </div>

      <div className="titlebar__controls">
        <button
          className="tb-pill"
          title={theme === "dark" ? "切换浅色模式" : "切换深色模式"}
          aria-label="Toggle theme"
          onClick={toggleTheme}
        >
          {theme === "dark" ? <Sun size={14} /> : <Moon size={14} />}
        </button>
        {showSettings && (
          <button
            className="tb-pill"
            title={t("tb.settings")}
            aria-label={t("tb.settings")}
            onClick={onSettings}
          >
            <Settings size={14} />
          </button>
        )}
        <button
          className="tb-pill"
          title={t("tb.minimize")}
          aria-label={t("tb.minimize")}
          onClick={() => void appWindow.minimize().catch(reportError)}
        >
          <Minus size={14} />
        </button>
        <button
          className="tb-pill tb-pill--close"
          title={t("tb.close")}
          aria-label={t("tb.close")}
          onClick={() => void appWindow.close().catch(reportError)}
        >
          <X size={14} />
        </button>
      </div>
    </header>
  );
}
