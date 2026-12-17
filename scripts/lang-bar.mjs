// README language bar: writes active/inactive, light/dark language badges to
// assets/readme/languages/ and rewrites the marker block in every README.
// Modelled after Dynesshely/Argus scripts/lang-bar.mjs (simplified: no browser).
//   node scripts/lang-bar.mjs
import { mkdir, readFile, writeFile } from "node:fs/promises";
import { join, resolve } from "node:path";

const root = resolve(import.meta.dirname, "..");
const outDir = join(root, "assets/readme/languages");
export const MARK_START = "<!-- languages:start · node scripts/lang-bar.mjs -->";
export const MARK_END = "<!-- languages:end -->";

export const readmes = [
  { key: "zh-CN", name: "简体中文", file: "README.md" },
  { key: "en-US", name: "English", file: "readme/README.en-US.md" },
  { key: "ja-JP", name: "日本語", file: "readme/README.ja-JP.md" },
  { key: "ko-KR", name: "한국어", file: "readme/README.ko-KR.md" },
  { key: "es-ES", name: "Español", file: "readme/README.es-ES.md" },
  { key: "fr-FR", name: "Français", file: "readme/README.fr-FR.md" },
  { key: "de-DE", name: "Deutsch", file: "readme/README.de-DE.md" },
  { key: "ru-RU", name: "Русский", file: "readme/README.ru-RU.md" },
];

const colors = {
  "light-active":   { fill: "#E3F4F0", stroke: "#2B7F76", fg: "#0E3F3A", weight: 600 },
  "light-inactive": { fill: "#FFFFFF", stroke: "#C9D1D9", fg: "#57606A", weight: 500 },
  "dark-active":    { fill: "#123B36", stroke: "#7FC9BF", fg: "#9BDCD2", weight: 600 },
  "dark-inactive":  { fill: "#161B22", stroke: "#30363D", fg: "#9AA1A9", weight: 500 },
};

const esc = (s) => s.replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;");

function textWidth(name) {
  let w = 0;
  for (const ch of name) w += ch.codePointAt(0) > 0x2e80 ? 13 : 7;
  return Math.max(36, Math.round(w));
}

function badgeSvg(name, state, theme) {
  const c = colors[theme + "-" + state];
  const tw = textWidth(name);
  const w = tw + 30;
  return [
    '<svg xmlns="http://www.w3.org/2000/svg" width="' + w + '" height="32" viewBox="0 0 ' + w + ' 32" role="img" aria-label="' + esc(name) + '">',
    '<title>' + esc(name) + '</title>',
    "<style>.t{font-family:'Segoe UI Variable Text','Segoe UI','Microsoft YaHei UI','Microsoft YaHei',system-ui,sans-serif}</style>",
    '<rect x=".5" y=".5" width="' + (w - 1) + '" height="31" rx="15.5" fill="' + c.fill + '" stroke="' + c.stroke + '"/>',
    '<text x="' + (w / 2) + '" y="20" text-anchor="middle" class="t" font-size="12.5" font-weight="' + c.weight + '" fill="' + c.fg + '" textLength="' + tw + '" lengthAdjust="spacing">' + esc(name) + '</text>',
    '</svg>',
    '',
  ].join("\n");
}

function badgePath(key, state, theme) {
  return "assets/readme/languages/" + key + "-" + state + "-" + theme + ".svg";
}

// Relative link from one README (at fromFile) to another README (targetFile).
function hrefFor(fromFile, targetFile) {
  if (fromFile === "README.md") return targetFile;
  if (targetFile === "README.md") return "../README.md";
  return targetFile.split("/").pop();
}

function langBar(currentFile) {
  const items = readmes.map((r) => {
    const active = r.file === currentFile;
    const state = active ? "active" : "inactive";
    const src = (theme) => (currentFile === "README.md" ? "" : "../") + badgePath(r.key, state, theme);
    return '<a href="' + hrefFor(currentFile, r.file) + '"><picture><source media="(prefers-color-scheme: dark)" srcset="' + src("dark") + '"><img src="' + src("light") + '" alt="' + r.name + '" height="32"></picture></a>';
  });
  const rows = [];
  for (let i = 0; i < items.length; i += 4) rows.push("  " + items.slice(i, i + 4).join("\n  "));
  return [MARK_START, '<p align="center">', rows.join("\n  <br>\n"), "</p>", MARK_END].join("\n");
}

const main = async () => {
  await mkdir(outDir, { recursive: true });
  for (const r of readmes) {
    for (const state of ["active", "inactive"]) {
      for (const theme of ["light", "dark"]) {
        await writeFile(join(outDir, r.key + "-" + state + "-" + theme + ".svg"), badgeSvg(r.name, state, theme), "utf8");
      }
    }
  }
  let changed = 0;
  for (const r of readmes) {
    const f = join(root, r.file);
    let text;
    try { text = await readFile(f, "utf8"); } catch { continue; }
    const a = text.indexOf(MARK_START), b = text.indexOf(MARK_END);
    if (a < 0 || b < a) { console.warn("no language markers in " + r.file); continue; }
    const next = text.slice(0, a) + langBar(r.file) + text.slice(b + MARK_END.length);
    if (next !== text) { await writeFile(f, next, "utf8"); changed++; }
  }
  console.log("lang-bar: " + readmes.length + " languages, " + changed + " READMEs updated");
};

if (import.meta.url === "file:///" + process.argv[1].replaceAll("\\", "/") || process.argv[1].endsWith("lang-bar.mjs")) {
  await main();
}
export { langBar, badgeSvg, hrefFor };
