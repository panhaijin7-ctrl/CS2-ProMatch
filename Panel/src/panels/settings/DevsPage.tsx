import { openUrl } from "@tauri-apps/plugin-opener";
import { Code2, ExternalLink } from "lucide-react";
import { useStore } from "../../state/store";
import { useT } from "../../i18n";
import { EDITION, UPSTREAM } from "../../data/devs";

export default function DevsPage() {
  const { reportError } = useStore();
  const t = useT();
  const open = async (url: string) => {
    try {
      await openUrl(url);
    } catch (error) {
      reportError(error);
    }
  };

  return (
    <div className="devs-page">
      <section className="edition-card">
        <button className="edition-profile" onClick={() => open(EDITION.profile)}>
          <span className="edition-mark" aria-hidden="true">PH</span>
          <span className="edition-text">
            <strong>@{EDITION.login}</strong>
            <span>{t("set.editionWork")}</span>
          </span>
          <ExternalLink size={18} aria-hidden="true" />
        </button>
        <div className="edition-footer">
          <button onClick={() => open(EDITION.url)}>
            <Code2 size={17} aria-hidden="true" />{EDITION.name}
            <ExternalLink size={13} aria-hidden="true" />
          </button>
          <button onClick={() => open(EDITION.url + "/blob/main/LICENSE")}>
            AGPL-3.0 <ExternalLink size={13} aria-hidden="true" />
          </button>
        </div>
      </section>
      <button className="edition-origin" onClick={() => open(EDITION.url + "/blob/main/NOTICE.md")}>
        {t("set.origin")} · {UPSTREAM.join(" / ")}
      </button>
    </div>
  );
}
