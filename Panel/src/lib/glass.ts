const THEME_KEY = "cs2bi.theme";
export type ThemeMode = "dark" | "light";

export function getInitialTheme(): ThemeMode {
  try {
    const saved = localStorage.getItem(THEME_KEY);
    if (saved === "light" || saved === "dark") return saved;
  } catch {
    /* ignore storage errors */
  }
  return "dark";
}

export function setThemeMode(mode: ThemeMode): void {
  document.documentElement.dataset.theme = mode;
  try {
    localStorage.setItem(THEME_KEY, mode);
  } catch {
    /* ignore */
  }
}

/**
 * Generates a procedural radial-bevel normal map (R=X normal, G=Y normal, 128=neutral)
 * matching liquidglass.onemorethink.dev's `pow(edge, 1.6)` perimeter lens refraction,
 * mounts Chromium WebView2 SVG `<filter>` defs, and attaches passive pointer-sheen tracking.
 */
export function applyGlassSupport(): boolean {
  setThemeMode(getInitialTheme());
  const supported = cssSupportsBackdrop();
  document.documentElement.classList.toggle("no-backdrop", !supported);
  if (supported) {
    mountLiquidGlassFilters();
    attachPointerSheen();
  }
  return supported;
}

function cssSupportsBackdrop(): boolean {
  try {
    return (
      CSS.supports("backdrop-filter", "blur(2px)") ||
      CSS.supports("-webkit-backdrop-filter", "blur(2px)")
    );
  } catch {
    return false;
  }
}

function buildBevelDisplacementDataUri(size = 128): string {
  const canvas = document.createElement("canvas");
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext("2d");
  if (!ctx) return "";
  const img = ctx.createImageData(size, size);
  const d = img.data;
  const half = (size - 1) / 2;

  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      // Normalized [-1, 1] superellipse rounded-rect distance so corners refract smoothly
      const nx = (x - half) / half;
      const ny = (y - half) / half;
      const r = Math.min(1, Math.pow(Math.pow(Math.abs(nx), 3.2) + Math.pow(Math.abs(ny), 3.2), 1 / 3.2));
      // Concentrates optical bend along the outer 34% perimeter bevel (`pow(edge, 1.65)`)
      const edge = Math.max(0, (r - 0.66) / 0.34);
      const strength = Math.pow(edge, 1.65);
      const len = Math.hypot(nx, ny) || 1;
      const dx = (nx / len) * strength;
      const dy = (ny / len) * strength;

      const idx = (y * size + x) * 4;
      d[idx] = Math.round(128 + dx * 127);     // R channel -> X displacement
      d[idx + 1] = Math.round(128 + dy * 127); // G channel -> Y displacement
      d[idx + 2] = 128;
      d[idx + 3] = 255;
    }
  }
  ctx.putImageData(img, 0, 0);
  return canvas.toDataURL("image/png");
}

function mountLiquidGlassFilters(): void {
  if (document.getElementById("lg-optical-defs")) return;
  const mapUri = buildBevelDisplacementDataUri(128);
  if (!mapUri) return;

  const ns = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(ns, "svg");
  svg.id = "lg-optical-defs";
  svg.setAttribute("aria-hidden", "true");
  svg.style.cssText = "position:fixed;width:0;height:0;pointer-events:none;opacity:0;";
  svg.innerHTML = `
    <defs>
      <filter id="lg-refract-card" x="-8%" y="-8%" width="116%" height="116%" color-interpolation-filters="sRGB">
        <feGaussianBlur in="SourceGraphic" stdDeviation="2.4" result="blur" />
        <feColorMatrix in="blur" type="saturate" values="1.52" result="sat" />
        <feImage href="${mapUri}" x="0%" y="0%" width="100%" height="100%" preserveAspectRatio="none" result="bevel" />
        <feDisplacementMap in="sat" in2="bevel" scale="22" xChannelSelector="R" yChannelSelector="G" result="warped" />
        <feOffset in="warped" dx="0.45" dy="0.2" result="rShift" />
        <feColorMatrix in="rShift" type="matrix" values="1 0 0 0 0  0 0 0 0 0  0 0 0 0 0  0 0 0 1 0" result="rChan" />
        <feColorMatrix in="warped" type="matrix" values="0 0 0 0 0  0 1 0 0 0  0 0 0 0 0  0 0 0 1 0" result="gChan" />
        <feOffset in="warped" dx="-0.45" dy="-0.2" result="bShift" />
        <feColorMatrix in="bShift" type="matrix" values="0 0 0 0 0  0 0 0 0 0  0 0 1 0 0  0 0 0 1 0" result="bChan" />
        <feBlend in="rChan" in2="gChan" mode="screen" result="rg" />
        <feBlend in="rg" in2="bChan" mode="screen" />
      </filter>
      <filter id="lg-refract-pill" x="-12%" y="-12%" width="124%" height="124%" color-interpolation-filters="sRGB">
        <feGaussianBlur in="SourceGraphic" stdDeviation="1.35" result="blur" />
        <feColorMatrix in="blur" type="saturate" values="1.6" result="sat" />
        <feImage href="${mapUri}" x="0%" y="0%" width="100%" height="100%" preserveAspectRatio="none" result="bevel" />
        <feDisplacementMap in="sat" in2="bevel" scale="32" xChannelSelector="R" yChannelSelector="G" />
      </filter>
    </defs>
  `;
  document.body.appendChild(svg);
  if (CSS.supports("backdrop-filter", "url(#lg-refract-card)")) {
    document.documentElement.classList.add("has-svg-refract");
  }
}

let sheenBound = false;
function attachPointerSheen(): void {
  if (sheenBound) return;
  sheenBound = true;
  let activeEl: HTMLElement | null = null;

  window.addEventListener(
    "pointermove",
    (e) => {
      const target = (e.target as HTMLElement | null)?.closest?.(
        ".glass, .lg-pill, .sidebar__item, .cmd-card, .team-card, .settings-row, .repo-card"
      ) as HTMLElement | null;
      if (activeEl && activeEl !== target) {
        activeEl.style.removeProperty("--sheen-alpha");
      }
      activeEl = target;
      if (!target) return;
      const rect = target.getBoundingClientRect();
      if (rect.width <= 0 || rect.height <= 0) return;
      const x = ((e.clientX - rect.left) / rect.width) * 100;
      const y = ((e.clientY - rect.top) / rect.height) * 100;
      target.style.setProperty("--mx", `${x.toFixed(1)}%`);
      target.style.setProperty("--my", `${y.toFixed(1)}%`);
      target.style.setProperty("--sheen-alpha", "1");
    },
    { passive: true }
  );
}
