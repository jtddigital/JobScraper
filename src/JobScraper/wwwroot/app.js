// JobScraper web UI. Talks to the local JSON API (see Web/WebUi.cs). Every URL is relative (api/..., with no leading
// slash), so the page also works under Home Assistant's ingress path prefix.
// Everything that comes from career sites is escaped before it goes into the page, and only http(s) links are followed.

const $ = (sel, root = document) => root.querySelector(sel);
const $$ = (sel, root = document) => [...root.querySelectorAll(sel)];
const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
const safeUrl = (u) => (/^https?:\/\//i.test(u || "") ? u : null);
const fmt = (n) => Number(n || 0).toLocaleString();
const isShortListed = (v) => !["", "n", "no", "0", "false", "-"].includes(String(v ?? "").trim().toLowerCase());
const matchClass = (m) => "m-" + (m ? m.toLowerCase() : "unscreened");
const fitClass = (n) => (n >= 70 ? "good" : n >= 50 ? "ok" : "weak");
const MATCHES = ["High", "Medium", "Low", "None", "Unscreened"];

async function api(path, body) {
  const options = body === undefined ? {} : {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-JobScraper": "1" },
    body: JSON.stringify(body),
  };
  const res = await fetch(path, options);
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.error || `${res.status} ${res.statusText}`);
  return data;
}

function ago(iso) {
  if (!iso) return "";
  const mins = Math.round((Date.now() - new Date(iso).getTime()) / 60000);
  if (mins < 1) return "just now";
  if (mins < 60) return `${mins} min ago`;
  if (mins < 24 * 60) return `${Math.round(mins / 60)} h ago`;
  return new Date(iso).toLocaleDateString(undefined, { month: "short", day: "numeric" });
}
const clock = (iso) => (iso ? new Date(iso).toLocaleTimeString(undefined, { hour: "numeric", minute: "2-digit" }) : "");

// ---------- state ----------

// The table's filter: the same model as saved views, the export and automations (Jobs/JobFilter.cs).
const DEFAULT_FILTER = {
  q: "", title: "", titleNot: "", company: "", companyNot: "", location: "", locationNot: "", site: "",
  postedWithin: null, includeUndated: false, postedUnknown: false, foundWithin: null, matches: ["High", "Medium"],
  starred: "", analyzed: null, minResumeFit: null, minContextFit: null, posting: "", status: "", source: "",
};
// Sorting: columns in priority order, e.g. [{ col: "match", dir: "desc" }, { col: "title", dir: "asc" }]; [] is no sorting.
const DEFAULT_SORTS = [{ col: "match", dir: "desc" }];
const DEFAULTS = { sorts: DEFAULT_SORTS, pageSize: 50 };
const STORE_KEY = "jobscraper.filters.v3";
const LEGACY_KEY = "jobscraper.filters.v2";

// Filters saved by the previous version of the page.
function legacyFilter(o) {
  const f = { ...DEFAULT_FILTER };
  for (const k of ["q", "title", "titleNot", "company", "companyNot", "location", "locationNot", "posting"]) if (typeof o[k] === "string") f[k] = o[k];
  if (o.star) f.starred = o.star;
  if (o.posted === "unknown") f.postedUnknown = true;
  else if (o.posted !== "" && o.posted != null) f.postedWithin = Number(o.posted);
  if (o.found) f.foundWithin = Number(o.found);
  if (Array.isArray(o.match)) f.matches = o.match;
  setFit(f, o.fit || "");
  return f;
}

const saved = (() => {
  try {
    const v3 = JSON.parse(localStorage.getItem(STORE_KEY) || "null");
    if (v3) return { ...v3, f: { ...DEFAULT_FILTER, ...v3.f }, sorts: v3.sorts ?? parseSorts(v3.sort, v3.dir) };
    const v2 = JSON.parse(localStorage.getItem(LEGACY_KEY) || "null");
    if (v2) return { sorts: parseSorts(v2.sort, v2.dir), pageSize: v2.pageSize, f: legacyFilter(v2) };
  } catch { /* start fresh */ }
  return {};
})();
const state = {
  ...DEFAULTS, f: { ...DEFAULT_FILTER }, ...saved, page: 1, total: 0, items: [], selected: null, detail: null, task: null, modalView: null,
  pendingRun: null, finishedTaskId: null, baselineTotal: null, scraper: null, views: [], viewId: saved.viewId ?? null,
};

function saveFilters() {
  localStorage.setItem(STORE_KEY, JSON.stringify({ f: state.f, sorts: state.sorts, pageSize: state.pageSize, viewId: state.viewId }));
}

// The AI fit column's single choice, in terms of the filter.
function setFit(f, v) {
  Object.assign(f, { analyzed: null, minResumeFit: null, minContextFit: null });
  if (v === "analyzed") f.analyzed = true;
  else if (v === "none") f.analyzed = false;
  else if (/^r\d+$/.test(v)) f.minResumeFit = Number(v.slice(1));
  else if (/^c\d+$/.test(v)) f.minContextFit = Number(v.slice(1));
}
function fitValue(f) {
  if (f.analyzed === false) return "none";
  if (f.minResumeFit != null && f.minContextFit != null) return "custom";
  if (f.minResumeFit != null) return "r" + f.minResumeFit;
  if (f.minContextFit != null) return "c" + f.minContextFit;
  return f.analyzed ? "analyzed" : "";
}
function postedValue(f) {
  if (f.postedUnknown) return "unknown";
  if (f.postedWithin == null) return "";
  return (f.includeUndated ? "u" : "") + f.postedWithin;
}
function setPosted(f, v) {
  Object.assign(f, { postedWithin: null, includeUndated: false, postedUnknown: v === "unknown" });
  if (/^u?\d+$/.test(v)) Object.assign(f, { postedWithin: Number(v.replace("u", "")), includeUndated: v.startsWith("u") });
}

// Shows a value in a select, adding an option for values the list doesn't offer (e.g. from a saved view).
function setSelect(sel, value, label) {
  sel.querySelectorAll("option.dyn").forEach((o) => { if (o.value !== value) o.remove(); });
  if (![...sel.options].some((o) => o.value === value)) sel.add(Object.assign(new Option(label, value), { className: "dyn" }));
  sel.value = value;
}

// Natural first-click direction for each column (matches the server).
function defaultDir(col) { return ["title", "company", "location", "posted"].includes(col) ? "asc" : "desc"; }

// "match:desc,title:asc" (or a single column with a direction, from older saved views) to a list; "none" is no sorting.
function parseSorts(sort, dir) {
  if (sort === "none") return [];
  if (!sort) return [...DEFAULT_SORTS];
  return String(sort).split(",").map((p) => p.split(":")).filter(([c]) => c)
    .map(([col, d]) => ({ col, dir: d || dir || defaultDir(col) }));
}
const sortParam = (sorts = state.sorts) => (sorts.length ? sorts.map((s) => `${s.col}:${s.dir}`).join(",") : "none");

// ---------- toast ----------

let toastTimer;
function toast(message, isError = false) {
  const t = $("#toast");
  t.textContent = message;
  t.className = "toast" + (isError ? " error" : "");
  t.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => (t.hidden = true), isError ? 8000 : 3000);
}

// ---------- header: stats, scraper status, new jobs ----------

async function loadStats(resetBaseline = false) {
  let s;
  try { s = await api("api/stats"); } catch { return; }
  state.stats = s;
  const chip = (label, value, act, title) => act
    ? `<button type="button" class="stat" data-act="${act}" title="${esc(title)}"><b>${fmt(value)}</b> ${label}</button>`
    : `<span class="stat static"><b>${fmt(value)}</b> ${label}</span>`;
  $("#stats").innerHTML = [
    chip("jobs", s.total, "all", "Show all jobs"),
    chip("new in 24h", s.newLastDay, "new", "Jobs found in the last 24 hours"),
    chip("High matches", s.matches?.High ?? 0, "high", "Titles that best match your resume and context"),
    chip("&#9733; shortlisted", s.shortlisted, "short", "Your shortlist"),
    chip("analyzed", s.analyzed, "analyzed", "Jobs with an AI analysis"),
    ...(s.applied ? [chip("applied", s.applied, "applied", "Jobs you marked as applied")] : []),
    ...(s.removed ? [chip("no longer posted", s.removed, "removed", "Jobs taken down from their sites (kept in the list, marked)")] : []),
    chip("companies", s.companies, "companies", "The companies scraped: settings, problems, adding more"),
  ].join("");

  // The scraper keeps adding jobs while you look; offer a refresh instead of reshuffling the table under you.
  if (resetBaseline || state.baselineTotal == null) state.baselineTotal = s.total;
  const added = s.total - state.baselineTotal;
  const prompt = $("#new-jobs");
  prompt.hidden = added <= 0;
  if (added > 0) prompt.textContent = `${fmt(added)} new job${added === 1 ? "" : "s"} found · Refresh`;
}

$("#stats").addEventListener("click", (e) => {
  const act = e.target.closest("[data-act]")?.dataset.act;
  if (!act) return;
  if (act === "companies") { openCompanies(); return; }
  Object.assign(state, DEFAULTS, { pageSize: state.pageSize, f: { ...DEFAULT_FILTER, matches: [] } });
  if (act === "new") state.f.foundWithin = 1;
  if (act === "high") state.f.matches = ["High"];
  if (act === "short") Object.assign(state, { sorts: [{ col: "fit", dir: "desc" }] }), (state.f.starred = "yes");
  if (act === "analyzed") Object.assign(state, { sorts: [{ col: "fit", dir: "desc" }] }), (state.f.analyzed = true);
  if (act === "removed") Object.assign(state, { sorts: [{ col: "found", dir: "desc" }] }), (state.f.posting = "removed");
  if (act === "applied") Object.assign(state, { sorts: [{ col: "found", dir: "desc" }] }), (state.f.status = "applied");
  state.viewId = null;
  reload();
});

$("#new-jobs").addEventListener("click", () => { loadJobs(); loadSites(); });

async function loadScraper() {
  try { state.scraper = await api("api/scraper"); } catch { return; }
  const s = state.scraper;
  const pill = $("#scraper-status");
  pill.hidden = false;
  pill.classList.toggle("busy", s.running > 0);
  pill.textContent = s.running > 0
    ? `Scraper: checking ${fmt(s.running)} site${s.running === 1 ? "" : "s"}`
    : `Scraper: idle${s.nextDueUtc ? ", next check " + clock(s.nextDueUtc) : ""}`;
  pill.title = `${fmt(s.polls)} site checks and ${fmt(s.newJobs)} new jobs since ${clock(s.startedUtc)}. Click for details.`;
}

// The Companies button's dot: every company's status in one (red if any is failing, yellow if any found no jobs).
async function loadCompanyStatus() {
  let s;
  try { s = await api("api/companies/status"); } catch { return; }
  const dot = $("#co-status-dot");
  const btn = $("#btn-companies");
  if (s.state === "none" && !s.fileErrors) { dot.hidden = true; btn.title = "The companies scraped: their settings, jobs and problems; add more"; return; }
  dot.hidden = false;
  dot.className = "dot " + ({ error: "error", warn: "warn", ok: "", none: "info" }[s.state] ?? "");
  const names = (list, n) => list.length ? `: ${list.join(", ")}${n > list.length ? `, and ${fmt(n - list.length)} more` : ""}` : "";
  const lines = [];
  if (s.failing) lines.push(`${fmt(s.failing)} failing${names(s.failingNames, s.failing)}`);
  if (s.fileErrors) lines.push(`${fmt(s.fileErrors)} site file${s.fileErrors === 1 ? "" : "s"} can't be read`);
  for (const p of s.pauses || [])
    lines.push(`${fmt(p.companies)} paused: ${p.platform} is refusing JobScraper until ${new Date(p.untilUtc).toLocaleTimeString(undefined, { hour: "numeric", minute: "2-digit" })}`);
  if (!lines.length) lines.push(s.ok === 1 ? "The company checked so far is OK" : `All ${fmt(s.ok)} companies checked so far are OK`);
  if (s.notRun) lines.push(`${fmt(s.notRun)} not run yet`);
  if (s.noJobs) lines.push(`${fmt(s.noJobs)} with no jobs posted right now (not a problem)${names(s.noJobsNames, s.noJobs)}`);
  btn.title = lines.join("\n") + "\nClick for details.";
  btn.setAttribute("aria-label", `Companies (${s.state === "error" ? "some failing" : s.state === "warn" ? "some paused" : "all OK"})`);
}

function schedulePlan(s) {
  const every = (m) => (m === 60 ? "every hour" : m % 60 === 0 ? `every ${m / 60} hours` : `every ${m} minutes`);
  const parts = (s.schedules || []).map((x) => `<b>${fmt(x.sites)}</b> site${x.sites === 1 ? "" : "s"} ${every(x.minutes)}`);
  return parts.length ? parts.join(" and ") : `each site every ${fmt(s.intervalMinutes)} minutes`;
}

function showScraperModal() {
  const s = state.scraper;
  if (!s) return;
  state.modalView = "scraper";
  openModal(`
    <h2 id="modal-title">Scraper</h2>
    <p>${s.running > 0 ? `Checking <b>${fmt(s.running)}</b> site${s.running === 1 ? "" : "s"} right now.` : "Idle between checks."}
      It checks ${schedulePlan(s)} for as long as JobScraper is running, whether or not this page is open.</p>
    <ul class="facts-list">
      <li>Running since <b>${esc(clock(s.startedUtc))}</b></li>
      <li><b>${fmt(s.polls)}</b> site checks, <b>${fmt(s.newJobs)}</b> new jobs recorded, <b>${fmt(s.failures)}</b> failed checks</li>
      ${s.lastPollUtc ? `<li>Last check finished ${esc(ago(s.lastPollUtc))}${s.lastSite ? ` (${esc(s.lastSite)})` : ""}</li>` : ""}
      ${s.nextDueUtc ? `<li>Next site due at <b>${esc(clock(s.nextDueUtc))}</b></li>` : ""}
    </ul>
    ${s.lastError ? `<p class="muted">Last failure: ${esc(s.lastError)}</p>` : ""}
    <div class="buttons"><button type="button" class="btn primary" data-act="close">Close</button></div>`);
}
$("#scraper-status").addEventListener("click", () => { loadScraper().then(showScraperModal); });

// ---------- column filters and sorting ----------

async function loadSites() {
  let sites;
  try { sites = await api("api/sites"); } catch { return; }
  $("#companies").innerHTML = sites.map((s) => `<option value="${esc(s.site)}">`).join("");
}

function matchLabel() {
  const m = state.f.matches;
  if (m.length === 0 || m.length === MATCHES.length) return "All";
  return m.join(", ");
}

function syncFilters() {
  const f = state.f;
  $("#f-q").value = f.q;
  $("#f-posting").value = f.posting;
  $("#f-source").value = f.source ?? "";
  $("#cf-title").value = f.title;
  $("#cf-company").value = f.company;
  $("#cf-location").value = f.location;
  $("#cf-title-x").value = f.titleNot;
  $("#cf-company-x").value = f.companyNot;
  $("#cf-location-x").value = f.locationNot;
  $("#cf-star").value = f.starred;
  setSelect($("#cf-posted"), postedValue(f), f.postedUnknown ? "No date" : `≤ ${f.postedWithin} days${f.includeUndated ? " or no date" : ""}`);
  setSelect($("#cf-found"), f.foundWithin == null ? "" : String(f.foundWithin), `${f.foundWithin} days`);
  const fit = fitValue(f);
  setSelect($("#cf-fit"), fit, fit === "custom" ? `R ≥ ${f.minResumeFit}, C ≥ ${f.minContextFit}`
    : fit.startsWith("r") ? `Resume ≥ ${f.minResumeFit}` : fit.startsWith("c") ? `Context ≥ ${f.minContextFit}` : fit);
  $("#page-size").value = String(state.pageSize);
  $$("#cf-match input[type=checkbox]").forEach((c) => (c.checked = f.matches.includes(c.value)));
  $("#cf-match .multi-btn").textContent = matchLabel() + " ▾";
  const statusSelect = $("#cf-status");
  if (statusSelect) statusSelect.value = f.status || "";
  for (const th of $$("thead th[data-col]")) {
    const i = state.sorts.findIndex((s) => s.col === th.dataset.col);
    const s = state.sorts[i];
    th.classList.toggle("sorted", i >= 0);
    th.setAttribute("aria-sort", i === 0 ? (s.dir === "asc" ? "ascending" : "descending") : "none");
    th.querySelector(".sort i").textContent = s ? ` ${s.dir === "asc" ? "▲" : "▼"}${state.sorts.length > 1 ? i + 1 : ""}` : "";
    const filtered = { star: f.starred, title: (f.title + f.titleNot).trim(), company: (f.company + f.companyNot).trim(),
      location: (f.location + f.locationNot).trim(), posted: postedValue(f), found: f.foundWithin ?? "", fit, status: f.status,
      match: f.matches.length && f.matches.length < MATCHES.length ? "x" : "" }[th.dataset.col];
    th.classList.toggle("filtered", Boolean(filtered));
  }
  renderViewPicker();
}

// A change made in the table. The picked saved view stays picked (shown as changed), so Save view can update it.
function reload() {
  state.page = 1;
  saveFilters();
  syncFilters();
  loadJobs();
}

// The filter is rebuilt from the visible controls on every change, so it's always exactly what they show: nothing set
// earlier (by a saved view, a header shortcut, an older version of the page) can stay in effect unseen.
function readControls() {
  const v = (id) => $(id)?.value ?? "";
  const f = { ...DEFAULT_FILTER, matches: $$("#cf-match input:checked").map((c) => c.value) };
  Object.assign(f, {
    q: v("#f-q"), posting: v("#f-posting"), source: v("#f-source"), title: v("#cf-title"), titleNot: v("#cf-title-x"), company: v("#cf-company"),
    companyNot: v("#cf-company-x"), location: v("#cf-location"), locationNot: v("#cf-location-x"), starred: v("#cf-star"),
    status: v("#cf-status"), foundWithin: v("#cf-found") === "" ? null : Number(v("#cf-found")),
  });
  f.site = state.f.site ?? ""; // set by "Show its jobs" on the Companies screen; shown in the filter summary
  setPosted(f, v("#cf-posted"));
  // "custom" is an AI fit combination from a saved view that the list can't offer; it stays until another choice is made.
  if (v("#cf-fit") === "custom") Object.assign(f, { analyzed: state.f.analyzed, minResumeFit: state.f.minResumeFit, minContextFit: state.f.minContextFit });
  else setFit(f, v("#cf-fit"));
  return f;
}

function fromControls() {
  state.f = readControls();
  reload();
}

// Text boxes wait for a pause in typing; lists and checkboxes apply at once. Every change re-reads every control.
let typingTimer;
for (const id of ["#f-q", "#cf-title", "#cf-company", "#cf-location", "#cf-title-x", "#cf-company-x", "#cf-location-x"])
  $(id).addEventListener("input", () => {
    clearTimeout(typingTimer);
    typingTimer = setTimeout(fromControls, 300);
  });
for (const id of ["#f-posting", "#f-source", "#cf-star", "#cf-posted", "#cf-found", "#cf-status", "#cf-fit"])
  $(id).addEventListener("change", () => { clearTimeout(typingTimer); fromControls(); });

// Click: sort by this column (again: reverse; a third time: stop sorting). Shift+click: add it as the next sort key,
// or reverse / remove it if it's already one.
$("thead").addEventListener("click", (e) => {
  const sortButton = e.target.closest(".sort");
  if (!sortButton) return;
  const col = sortButton.dataset.sort;
  const natural = defaultDir(col);
  const i = state.sorts.findIndex((s) => s.col === col);
  const next = (s) => (s.dir === natural ? { col, dir: natural === "asc" ? "desc" : "asc" } : null); // natural → reverse → off
  if (e.shiftKey) {
    if (i < 0) state.sorts = [...state.sorts, { col, dir: natural }];
    else {
      const n = next(state.sorts[i]);
      state.sorts = n ? state.sorts.map((s, j) => (j === i ? n : s)) : state.sorts.filter((_, j) => j !== i);
    }
  } else if (state.sorts.length === 1 && i === 0) {
    const n = next(state.sorts[0]);
    state.sorts = n ? [n] : [];
  } else {
    state.sorts = [{ col, dir: natural }];
  }
  reload();
});

// Title match: a small checklist.
const multi = $("#cf-match");
multi.querySelector(".multi-btn").addEventListener("click", () => {
  const menu = multi.querySelector(".multi-menu");
  menu.hidden = !menu.hidden;
  multi.querySelector(".multi-btn").setAttribute("aria-expanded", String(!menu.hidden));
});
multi.querySelector(".multi-menu").addEventListener("change", fromControls);
multi.querySelector(".multi-links").addEventListener("click", (e) => {
  const set = e.target.closest("[data-set]")?.dataset.set;
  if (!set) return;
  const wanted = set === "all" ? [] : ["High", "Medium"];
  $$("#cf-match input[type=checkbox]").forEach((c) => (c.checked = wanted.includes(c.value)));
  fromControls();
});
document.addEventListener("click", (e) => {
  if (!multi.contains(e.target)) multi.querySelector(".multi-menu").hidden = true;
});

$("#page-size").addEventListener("change", (e) => { state.pageSize = Number(e.target.value); reload(); });
const resetFilters = () => { Object.assign(state, DEFAULTS, { pageSize: state.pageSize, f: { ...DEFAULT_FILTER }, viewId: null }); reload(); };
$("#f-reset").addEventListener("click", resetFilters);
// On a phone the column headers (sort and per-column filters) fold away behind one button.
$("#f-columns").addEventListener("click", (e) => {
  const open = document.body.classList.toggle("show-cols");
  e.currentTarget.setAttribute("aria-expanded", String(open));
});
$("#empty-reset").addEventListener("click", resetFilters);
$("#prev").addEventListener("click", () => { if (state.page > 1) { state.page--; loadJobs(); } });
$("#next").addEventListener("click", () => { if (state.page * state.pageSize < state.total) { state.page++; loadJobs(); } });
$("#refresh").addEventListener("click", () => { loadJobs(); loadSites(); });

// ---------- saved views ----------

async function loadViews() {
  try { state.views = await api("api/views"); } catch { return; }
  if (state.viewId && !state.views.some((v) => v.id === state.viewId)) state.viewId = null;
  renderViewPicker();
}

// Filters and sorting in one comparable string: empty values, key order and the order of title matches don't count.
function viewKey(f, sorts) {
  const c = {};
  for (const k of Object.keys(DEFAULT_FILTER)) {
    let v = f?.[k];
    if (Array.isArray(v)) v = [...v].sort();
    else if (typeof v === "string") v = v.trim() || null;
    c[k] = v ?? null;
  }
  return JSON.stringify(c) + "|" + sortParam(sorts);
}
const viewChanged = (v) => viewKey(state.f, state.sorts) !== viewKey({ ...DEFAULT_FILTER, ...v.filter }, parseSorts(v.sort, v.dir));

function renderViewPicker() {
  const sel = $("#f-view");
  if (!sel) return;
  const current = state.views.find((v) => v.id === state.viewId);
  const changed = current ? viewChanged(current) : false;
  sel.innerHTML = `<option value="">${state.views.length ? "Saved views…" : "No saved views"}</option>` +
    state.views.map((v) => `<option value="${v.id}">${esc(v.name)}${v.id === current?.id && changed ? " (changed)" : ""}</option>`).join("");
  sel.value = current ? String(current.id) : "";
  sel.title = changed ? "The table's filters or sorting differ from this saved view. Save view keeps them in it." : "";
  $("#view-update").hidden = !changed;
  $("#view-delete").hidden = !current;
}

function applyView(v) {
  Object.assign(state, { f: { ...DEFAULT_FILTER, ...v.filter }, sorts: parseSorts(v.sort, v.dir), viewId: v.id });
  reload();
}

// Save view: the table's filters and sorting into the picked view, under its name.
async function updateView() {
  const current = state.views.find((v) => v.id === state.viewId);
  if (!current) return;
  try {
    const v = await api("api/views", { id: current.id, name: current.name, filter: state.f, sort: sortParam() });
    await loadViews();
    const follows = (auto.data?.automations ?? []).filter((x) => x.automation.followView && x.automation.viewId === v.id).length;
    toast(`Saved the view “${v.name}”.` + (follows ? ` ${follows === 1 ? "The automation that follows it uses" : `The ${follows} automations that follow it use`} the new filters from now on.` : ""));
    if (follows) loadAutomation();
  } catch (e) {
    toast(e.message, true);
  }
}

$("#f-view").addEventListener("change", (e) => {
  const v = state.views.find((x) => String(x.id) === e.target.value);
  if (v) applyView(v);
  else { state.viewId = null; saveFilters(); renderViewPicker(); }
});

function showSaveView() {
  state.modalView = "save-view";
  openModal(`
    <h2 id="modal-title">Save as a new view</h2>
    <p class="muted">Saves the table's filters and sorting under a name, to use again here, in the export and in automations.
      To change the view that's picked instead, use <b>Save view</b>.</p>
    <label class="field"><span>Name</span><input type="text" id="view-name" maxlength="80" autocomplete="off" value=""></label>
    <p class="muted small" id="view-name-note"></p>
    <div class="buttons"><button type="button" class="btn" data-act="close">Cancel</button>
      <button type="button" class="btn primary" data-act="view-save-confirm">Save</button></div>`);
  const input = $("#view-name");
  const note = () => {
    const same = state.views.find((v) => v.name.toLowerCase() === input.value.trim().toLowerCase());
    const follows = same ? (auto.data?.automations ?? []).filter((x) => x.automation.followView && x.automation.viewId === same.id).length : 0;
    $("#view-name-note").textContent = same ? `This replaces the saved view “${same.name}”.` +
      (follows ? ` Automations that follow it use the new filters.` : "") : "";
  };
  input.addEventListener("input", note);
  input.addEventListener("keydown", (e) => { if (e.key === "Enter") saveView(); });
  note();
  input.focus();
  input.select();
}

async function saveView() {
  const name = $("#view-name").value.trim();
  try {
    const v = await api("api/views", { name, filter: state.f, sort: sortParam() });
    closeModal();
    await loadViews();
    state.viewId = v.id;
    saveFilters();
    renderViewPicker();
    toast(`Saved the view “${v.name}”.`);
  } catch (e) {
    toast(e.message, true);
  }
}

function confirmDeleteView() {
  const v = state.views.find((x) => x.id === state.viewId);
  if (!v) return;
  state.modalView = "delete-view";
  openModal(`<h2 id="modal-title">Delete the view “${esc(v.name)}”?</h2>
    <p>The table keeps its filters; only the saved name goes. Automations that follow it keep its current filters as their own conditions.</p>
    <div class="buttons"><button type="button" class="btn" data-act="close">Keep it</button>
      <button type="button" class="btn danger" data-act="view-delete-confirm" data-id="${v.id}">Delete</button></div>`);
}

async function deleteView(id) {
  try {
    await api(`api/views/${id}/delete`, {});
    closeModal();
    state.viewId = null;
    saveFilters();
    await loadViews();
    toast("View deleted.");
  } catch (e) {
    toast(e.message, true);
  }
}

$("#view-save").addEventListener("click", showSaveView);
$("#view-update").addEventListener("click", updateView);
$("#view-delete").addEventListener("click", confirmDeleteView);

// ---------- jobs table ----------

function query() {
  return new URLSearchParams({ filter: JSON.stringify(state.f), sort: sortParam(), page: state.page, pageSize: state.pageSize });
}

let jobsRequest = 0;
async function loadJobs() {
  const request = ++jobsRequest;
  try {
    const data = await api("api/jobs?" + query());
    if (request !== jobsRequest) return; // a newer request replaced this one
    state.total = data.total;
    state.items = data.items;
    renderRows();
    loadStats(true);
  } catch (e) {
    toast("Could not load jobs: " + e.message, true);
  }
}

function postedText(days, atLeast) {
  if (days == null) return "—";
  return days === 0 ? "today" : `${days}${atLeast ? "+" : ""}d`;
}

function fitPills(j) {
  if (!j.analyzed) return `<span class="muted">—</span>`;
  const pill = (label, n, title) => `<span class="pill ${fitClass(n)}" title="${title}">${label} ${n}</span>`;
  return `<span class="fit">${j.resumeFit != null ? pill("R", j.resumeFit, "Resume fit") : ""}${j.contextFit != null ? pill("C", j.contextFit, "Context fit") : ""}</span>`;
}

function renderRows() {
  $("#rows").innerHTML = state.items.map((j) => {
    const reason = j.analyzed && j.resumeRelevance ? j.resumeRelevance : j.titleReason;
    const classes = [state.selected === j.key ? "selected" : "", j.removedUtc ? "removed" : "", j.status === "rejected" ? "rejected" : ""]
      .filter(Boolean).join(" ");
    const gone = j.removedUtc
      ? ` <span class="badge gone" title="The scraper noticed it was gone on ${esc(new Date(j.removedUtc).toLocaleString())}">No longer posted · ${esc(ago(j.removedUtc))}</span>` : "";
    return `<tr data-key="${esc(j.key)}"${classes ? ` class="${classes}"` : ""}>
      <td class="c-star"><button type="button" class="star" aria-pressed="${j.shortListed}" aria-label="Shortlist" title="${j.shortListed ? "Remove from shortlist" : "Add to shortlist"}">&#9733;</button></td>
      <td class="title-cell"><div><span class="t">${esc(j.title)}</span>${gone}</div>${reason ? `<div class="reason">${esc(reason)}</div>` : ""}</td>
      <td class="c-company">${esc(j.company)}${j.via ? ` <span class="tag via" title="Found through the job search ${esc(j.via)}, not the company's own site">via ${esc(j.via)}</span>` : ""}</td>
      <td class="c-location loc muted">${esc(j.location)}</td>
      <td class="c-posted num">${postedText(j.days, j.daysAtLeast)}</td>
      <td class="c-found num muted" title="${esc(j.firstSeenUtc)}">${esc(ago(j.firstSeenUtc))}</td>
      <td class="c-match"><span class="badge ${matchClass(j.titleMatch)}">${esc(j.titleMatch || "Unscreened")}</span></td>
      <td class="c-fit">${fitPills(j)}</td>
      <td class="c-status">${statusButtons(j.status)}</td>
    </tr>`;
  }).join("");
  $("#empty").hidden = state.items.length > 0;
  const from = state.total ? (state.page - 1) * state.pageSize + 1 : 0;
  $("#count").textContent = `${fmt(from)}–${fmt(Math.min(state.page * state.pageSize, state.total))} of ${fmt(state.total)} jobs`;
  const active = describeFilter(state.f);
  $("#count").title = active ? `Showing: ${active}` : "Showing all jobs";
  $("#f-active").textContent = active ? `Filtering: ${active}` : "";
  $("#prev").disabled = state.page <= 1;
  $("#next").disabled = state.page * state.pageSize >= state.total;
}

$("#rows").addEventListener("click", (e) => {
  const tr = e.target.closest("tr[data-key]");
  if (!tr) return;
  const mark = e.target.closest("[data-status]");
  if (mark) setStatus(tr.dataset.key, mark.dataset.status);
  else if (e.target.closest(".star")) toggleStar(tr.dataset.key);
  else openDrawer(tr.dataset.key);
});

// What the filter keeps, in words (shown under the table, so nothing filters unseen).
function describeFilter(f) {
  const parts = [];
  const m = f.matches ?? [];
  if (m.length && m.length < MATCHES.length) parts.push(`title match ${m.join("/")}`);
  if (f.q?.trim()) parts.push(`search "${f.q.trim()}"`);
  for (const [k, label] of [["title", "title has"], ["titleNot", "title has none of"], ["company", "company"], ["companyNot", "company not"],
    ["location", "location"], ["locationNot", "location not"], ["site", "site"]])
    if (f[k]?.trim()) parts.push(`${label} ${f[k].trim()}`);
  if (f.postedUnknown) parts.push("no posting date");
  else if (f.postedWithin != null) parts.push(`posted ≤ ${f.postedWithin} days${f.includeUndated ? " or no date" : ""}`);
  if (f.foundWithin != null) parts.push(`found in ${f.foundWithin} days`);
  if (f.starred) parts.push(f.starred === "yes" ? "starred" : "not starred");
  if (f.analyzed != null) parts.push(f.analyzed ? "analyzed" : "not analyzed");
  if (f.minResumeFit != null) parts.push(`resume fit ≥ ${f.minResumeFit}`);
  if (f.minContextFit != null) parts.push(`context fit ≥ ${f.minContextFit}`);
  if (f.posting) parts.push(f.posting === "open" ? "still posted" : "no longer posted");
  if (f.status) parts.push({ none: "not marked", applied: "applied", rejected: "not interested", active: "not interested hidden" }[f.status] ?? f.status);
  if (f.source) parts.push(f.source === "direct" ? "from company sites" : "from job searches");
  return parts.join(" · ");
}

// ---------- shortlist ----------

function shortListedNow(key) {
  const row = state.items.find((j) => j.key === key);
  if (row) return row.shortListed;
  return state.detail?.Key === key ? isShortListed(state.detail.ShortList) : false;
}

function showStar(key, on) {
  const row = state.items.find((j) => j.key === key);
  if (row) row.shortListed = on;
  for (const tr of $$("#rows tr[data-key]")) {
    if (tr.dataset.key !== key) continue;
    const star = tr.querySelector(".star");
    star.setAttribute("aria-pressed", String(on));
    star.title = on ? "Remove from shortlist" : "Add to shortlist";
  }
  if (state.detail?.Key === key) {
    state.detail.ShortList = on ? "x" : "";
    renderDrawer();
  }
}

async function toggleStar(key) {
  const on = !shortListedNow(key);
  showStar(key, on);
  try {
    await api("api/shortlist", { keys: [key], on });
    toast(on ? "Added to your shortlist" : "Removed from your shortlist");
    if (state.f.starred) loadJobs(); // the job may no longer belong in the list
    else loadStats();
  } catch (e) {
    showStar(key, !on);
    toast(e.message, true);
  }
}

// ---------- your review: applied / not interested ----------

const STATUS_LABEL = { applied: "Applied", rejected: "Not interested" };

function statusButtons(status) {
  return `<span class="marks">
    <button type="button" class="mark applied" data-status="applied" aria-pressed="${status === "applied"}" title="${status === "applied" ? "Applied (click to clear)" : "Mark as applied"}">✓</button>
    <button type="button" class="mark rejected" data-status="rejected" aria-pressed="${status === "rejected"}" title="${status === "rejected" ? "Not interested (click to clear)" : "Mark as not interested"}">✕</button>
  </span>`;
}

function statusNow(key) {
  return state.items.find((j) => j.key === key)?.status ?? (state.detail?.Key === key ? state.detail.Status : "") ?? "";
}

function showStatus(key, status) {
  const row = state.items.find((j) => j.key === key);
  if (row) row.status = status;
  for (const tr of $$("#rows tr[data-key]")) {
    if (tr.dataset.key !== key) continue;
    tr.classList.toggle("rejected", status === "rejected");
    tr.querySelector("td.c-status").innerHTML = statusButtons(status);
  }
  if (state.detail?.Key === key) {
    state.detail.Status = status;
    renderDrawer();
  }
}

// Clicking the current mark clears it.
async function setStatus(key, status) {
  const before = statusNow(key);
  const next = before === status ? "" : status;
  showStatus(key, next);
  try {
    await api("api/status", { keys: [key], status: next });
    toast(next ? `Marked as ${STATUS_LABEL[next].toLowerCase()}` : "Mark cleared");
    if (state.f.status) loadJobs(); // the job may no longer belong in the list
    else loadStats();
  } catch (e) {
    showStatus(key, before);
    toast(e.message, true);
  }
}

// ---------- job details ----------

async function openDrawer(key) {
  state.selected = key;
  for (const tr of $$("#rows tr[data-key]")) tr.classList.toggle("selected", tr.dataset.key === key);
  try {
    state.detail = await api("api/job?key=" + encodeURIComponent(key));
  } catch (e) {
    toast("Could not load the job: " + e.message, true);
    return;
  }
  renderDrawer();
  closeProfile();
  closeAutomation();
  closeSettings();
  $("#drawer").hidden = false;
  $("#scrim").hidden = false;
  $("#drawer").focus();
}

function closeDrawer() {
  $("#drawer").hidden = true;
  $("#drawer").classList.remove("over");
  syncScrim();
  state.selected = null;
  state.detail = null;
  for (const tr of $$("#rows tr.selected")) tr.classList.remove("selected");
}

function fitCard(title, fit, relevance, rationale) {
  if (fit === "" || fit == null) return "";
  const n = Math.max(0, Math.min(100, Number(fit) || 0));
  return `<div class="fitcard">
    <div class="muted">${title}</div>
    <div class="score">${n}<small> / 100</small></div>
    <div class="bar"><i class="${fitClass(n)}" style="width:${n}%"></i></div>
    <div class="label">${esc(relevance)}</div>
    <div>${esc(rationale)}</div>
  </div>`;
}

function renderDrawer() {
  const d = state.detail;
  if (!d) return;
  const url = safeUrl(d.Url);
  const on = isShortListed(d.ShortList);
  const analyzed = Boolean(d.AnalyzedUtc);
  const days = d.DaysSincePosted;
  const facts = [
    days ? (days === "0" ? "Posted today" : `Posted ${days} days ago`) : "Posting date not published",
    d.FirstSeenUtc ? `Found ${new Date(d.FirstSeenUtc).toLocaleDateString()}` : "",
    d.Department, d.Seniority, d.WorkMode && d.WorkMode !== "Not stated" ? d.WorkMode : "",
    d.Salary && d.Salary !== "Not stated" ? d.Salary : "",
    d.SalaryEstimate ? `Estimated ${Number(d.SalaryEstimate).toLocaleString()} a year` : "",
    d.Status ? `${STATUS_LABEL[d.Status] ?? d.Status}${d.StatusUtc ? " · " + new Date(d.StatusUtc).toLocaleDateString() : ""}` : "",
  ].filter(Boolean).map((f) => `<span class="fact">${esc(f)}</span>`).join("");
  const reqs = (d.KeyRequirements || "").split(";").map((r) => r.trim()).filter(Boolean);

  $("#drawer").innerHTML = `
    <button type="button" class="close" data-act="close" aria-label="Close">&times;</button>
    <h2>${esc(d.Title)}</h2>
    <div class="sub"><button type="button" class="link inline company-link" data-act="open-company" title="Open ${esc(d.Site)} on the Companies screen: its settings, checks and problems">${esc(d.Company || d.Site)}</button>${d.Location ? " · " + esc(d.Location) : ""}</div>
    ${d.RemovedUtc ? `<div class="callout warn gone-note"><b>No longer posted.</b> The scraper noticed on
      ${esc(new Date(d.RemovedUtc).toLocaleString())} that ${esc(d.Site)} no longer lists this job, so the link may not work.
      It stays in your list.</div>` : ""}
    <div class="row-actions">
      ${url ? `<a class="btn primary" href="${esc(url)}" target="_blank" rel="noopener noreferrer">Open posting &#8599;</a>` : ""}
      <button type="button" class="btn" data-act="star" aria-pressed="${on}">${on ? "&#9733; On your shortlist" : "&#9734; Add to shortlist"}</button>
      <button type="button" class="btn" data-act="analyze">${analyzed ? "Re-analyze" : "Analyze this job"}</button>
      <button type="button" class="btn mark-btn" data-act="status" data-status="applied" aria-pressed="${d.Status === "applied"}">✓ ${d.Status === "applied" ? "Applied" : "I've applied"}</button>
      <button type="button" class="btn mark-btn" data-act="status" data-status="rejected" aria-pressed="${d.Status === "rejected"}">✕ Not interested</button>
    </div>
    <div class="facts">${facts}</div>
    <div class="section">
      <h3>Title match</h3>
      ${d.TitleMatch ? `<span class="badge ${matchClass(d.TitleMatch)}">${esc(d.TitleMatch)}</span> ${esc(d.TitleReason)}` : `<span class="muted">Not screened yet.</span>`}
    </div>
    <div class="section">
      <h3>AI analysis</h3>
      ${analyzed ? `
        <div class="fitcards">
          ${fitCard("Resume fit", d.ResumeFit, d.ResumeRelevance, d.ResumeRationale)}
          ${fitCard("Context fit", d.ContextFit, d.ContextRelevance, d.ContextRationale)}
        </div>
        <p>${esc(d.Summary)}</p>
        ${reqs.length ? `<h3>Key requirements</h3><ul class="reqs">${reqs.map((r) => `<li>${esc(r)}</li>`).join("")}</ul>` : ""}
        <p class="muted">Analyzed ${esc(new Date(d.AnalyzedUtc).toLocaleString())}</p>`
      : `<p class="muted">Not analyzed yet. Star it and use “Analyze shortlist”, or analyze just this job.</p>`}
    </div>
    ${d.Description ? `<details class="section posting-box"><summary><h3>Job description</h3></summary>
      <div class="md">${renderMarkdown(d.Description)}</div></details>` : ""}`;
}

$("#drawer").addEventListener("click", (e) => {
  const act = e.target.closest("[data-act]")?.dataset.act;
  const d = state.detail;
  if (act === "close") closeDrawer();
  if (!d) return;
  if (act === "open-company") {
    const row = state.items.find((j) => j.key === d.Key);
    if (row?.via) openEmployer(d.Company || row.company);
    else openCompany(d.Site);
  }
  if (act === "star") toggleStar(d.Key);
  if (act === "analyze") startAi({ kind: "analyze", keys: [d.Key], redo: Boolean(d.AnalyzedUtc) });
  if (act === "status") setStatus(d.Key, e.target.closest("[data-status]").dataset.status);
});
$("#scrim").addEventListener("click", () => { closeDrawer(); closeProfile(); closeAutomation(); closeSettings(); closeCompanies(); });

// ---------- AI runs ----------

function openModal(html, wide = false) {
  $("#modal-box").className = "modal-box" + (wide ? " wide" : "");
  $("#modal-box").innerHTML = html;
  $("#modal").hidden = false;
}

function closeModal() {
  $("#modal").hidden = true;
  state.modalView = null;
}

const money = (lo, hi) => (hi < 0.01 ? "under $0.01" : `$${lo.toFixed(2)}–$${hi.toFixed(2)}`);
const about = (p) => (p.lowUsd == null ? "" : p.highUsd < 0.01 ? "under $0.01" : `about ${money(p.lowUsd, p.highUsd)}`);

function sampleList(p) {
  const more = p.items > p.sample.length ? `<li>… and ${fmt(p.items - p.sample.length)} more</li>` : "";
  return p.sample.map((s) => `<li>${esc(s)}</li>`).join("") + more;
}

async function startAi(request) {
  if (state.task?.state === "running") { showTaskModal(); return; }
  state.modalView = "plan";
  openModal(`<h2 id="modal-title">Checking…</h2><p class="muted">Working out what would be sent. Nothing is sent yet.</p>`);
  let plan;
  try {
    plan = await api("api/ai/plan", request);
  } catch (e) {
    const fix = /resume/i.test(e.message) ? `<button type="button" class="btn primary" data-act="open-profile">Upload your resume</button>` : "";
    openModal(`<h2 id="modal-title">Can't start</h2><p class="error">${esc(e.message)}</p>
      <div class="buttons"><button type="button" class="btn" data-act="close">Close</button>${fix}</div>`);
    return;
  }
  const title = plan.kind === "titles" ? "Screen new titles" : request.keys ? "Analyze this job" : "Analyze your shortlist";
  if (plan.items === 0) {
    const why = plan.kind === "titles" ? "Every job title is already screened."
      : plan.candidates === 0 ? "Your shortlist is empty: star some jobs first." : "Everything on your shortlist is already analyzed.";
    openModal(`<h2 id="modal-title">${title}</h2><p>${why}</p>
      <div class="buttons"><button type="button" class="btn" data-act="close">Close</button></div>`);
    return;
  }
  state.pendingRun = request;
  state.plan = plan;
  const titles = plan.kind === "titles";
  const noun = titles ? "titles" : "jobs", done = titles ? "screened" : "analyzed";
  // After the resume or context changed, jobs with results from the earlier version can be redone or left as they are.
  const choice = plan.earlier > 0 && plan.onlyNew?.items > 0;
  let body;
  if (choice) {
    const o = plan.onlyNew;
    body = `
      <p>Your resume or context changed after ${fmt(plan.earlier)} of these ${noun} were ${done}.
        Using <b>${esc(plan.model)}</b> (effort ${esc(plan.effort)}), do:</p>
      <div class="choices">
        <label class="choice"><input type="radio" name="scope" value="new" checked>
          <span><b>Only the ${fmt(o.items)} ${noun} not ${done} yet</b>, ${about(o)}
            <span class="muted">Results made with the earlier version stay as they are.</span></span></label>
        <label class="choice"><input type="radio" name="scope" value="all">
          <span><b>All ${fmt(plan.items)} ${noun}</b> against your current resume and context, ${about(plan)}
            <span class="muted">Redoes the ${fmt(plan.earlier)} ${done} with the earlier version.</span></span></label>
      </div>
      <p class="muted small">Estimates at list prices.</p>`;
  } else {
    const what = titles
      ? `<b>${fmt(plan.items)}</b> titles not screened yet, in <b>${fmt(plan.requests)}</b> requests`
      : `<b>${fmt(plan.items)}</b> job${plan.items === 1 ? "" : "s"}`;
    const redo = plan.earlier > 0 && !request.redo
      ? `<p class="muted">${plan.earlier === plan.items ? "All of them were" : `${fmt(plan.earlier)} of them were`} ${done} with an earlier
          version of your resume or context; this redoes them against the current one.</p>` : "";
    body = `
      <p class="estimate">${what} with <b>${esc(plan.model)}</b> (effort ${esc(plan.effort)}).</p>
      ${plan.lowUsd != null ? `<p>Estimated cost: <b>${money(plan.lowUsd, plan.highUsd)}</b> at list prices.</p>` : ""}${redo}`;
  }
  // One job: its description is read from the site (or the saved copy) into an editable Markdown field; what's in the
  // field is what gets analyzed. Paste it yourself when the site won't give it.
  const single = request.kind === "analyze" && request.keys?.length === 1;
  const paste = single ? `
    <details class="posting-box" id="posting-box">
      <summary><b>Job description</b> <span class="muted small" id="posting-state">reading it from the site…</span></summary>
      <div class="seg posting-tabs" role="group" aria-label="Job description">
        <button type="button" data-act="posting-mode" data-mode="edit" aria-pressed="true">Edit</button>
        <button type="button" data-act="posting-mode" data-mode="preview" aria-pressed="false">Preview</button>
      </div>
      <textarea id="paste-posting" rows="12" spellcheck="false"
        placeholder="Paste the posting here if JobScraper can't read it from the site. Markdown is fine: # headings, - lists, **bold**."></textarea>
      <div id="posting-preview" class="md" hidden></div>
      <p class="muted small">This is the posting's own text, only turned into Markdown; what's here is what gets analyzed.
        <button type="button" class="link inline" data-act="posting-refresh">Read it again from the site</button></p>
    </details>` : "";
  openModal(`
    <h2 id="modal-title">${title}</h2>
    ${body}
    <ul class="sample" id="plan-sample">${sampleList(choice ? plan.onlyNew : plan)}</ul>
    ${paste}
    <div class="buttons">
      <button type="button" class="btn" data-act="close">Cancel</button>
      <button type="button" class="btn primary" data-act="run">Run</button>
    </div>`);
  if (single) {
    state.postingKey = request.keys[0];
    loadPosting(request.keys[0]);
  }
}

// The Analyze dialog's job description: the saved copy, or read from the site (refresh), as Markdown.
let postingSeq = 0;
async function loadPosting(key, refresh = false) {
  const seq = ++postingSeq;
  const box = $("#posting-box"), stateEl = $("#posting-state"), field = $("#paste-posting");
  if (!box) return;
  stateEl.textContent = "reading it from the site…";
  stateEl.classList.remove("error");
  let r;
  try {
    r = await api("api/posting?" + new URLSearchParams({ key, refresh: String(refresh) }));
  } catch (e) {
    r = { markdown: null, problem: e.message };
  }
  if (seq !== postingSeq || !$("#posting-box")) return;
  if (r.markdown) {
    // Don't overwrite what you've typed or edited meanwhile.
    if (!field.value.trim() || field.dataset.loaded === field.value) {
      field.value = r.markdown;
      field.dataset.loaded = r.markdown;
    }
    const from = r.source === "pasted" ? `your edited copy, saved ${ago(r.savedUtc)}` : r.savedUtc ? `read from the site ${ago(r.savedUtc)}, saved` : "read from the site just now";
    stateEl.textContent = `${from} · ${fmt(r.markdown.length)} characters${r.problem ? ` · ${r.problem}` : ""}`;
    if (!$("#posting-preview").hidden) $("#posting-preview").innerHTML = renderMarkdown(field.value);
  } else {
    stateEl.textContent = `couldn't read it: ${r.problem ?? "no text found"}. Paste it below.`;
    stateEl.classList.add("error");
    box.open = true;
    field.focus();
  }
}

// A small, safe Markdown renderer (everything is escaped first): headings, lists, bold, italics, code, links, quotes, rules, tables.
function renderMarkdown(md) {
  const inline = (s) => esc(s)
    .replace(/`([^`]+)`/g, "<code>$1</code>")
    .replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>")
    .replace(/(^|[^*])\*([^*\s][^*]*?)\*(?!\*)/g, "$1<em>$2</em>")
    .replace(/\[([^\]]+)\]\((https?:\/\/[^\s)]+|mailto:[^\s)]+)\)/g, (m, text, url) => `<a href="${url}" target="_blank" rel="noopener noreferrer">${text}</a>`);
  const lines = String(md ?? "").replace(/\r\n/g, "\n").split("\n");
  const out = [];
  let para = [], list = null, code = null;
  const flushPara = () => { if (para.length) out.push(`<p>${para.map(inline).join("<br>")}</p>`); para = []; };
  const closeLists = () => { while (list?.length) out.push(`</${list.pop()}>`); list = null; };
  for (const raw of lines) {
    if (code !== null) {
      if (raw.startsWith("```")) { out.push(`<pre><code>${esc(code.join("\n"))}</code></pre>`); code = null; } else code.push(raw);
      continue;
    }
    if (raw.startsWith("```")) { flushPara(); closeLists(); code = []; continue; }
    const item = raw.match(/^( *)(- |\* |\d+\. )(.*)$/);
    if (item) {
      flushPara();
      const depth = Math.floor(item[1].length / 2), tag = /\d/.test(item[2]) ? "ol" : "ul";
      list ??= [];
      while (list.length > depth + 1) out.push(`</${list.pop()}>`);
      while (list.length < depth + 1) { out.push(`<${tag}>`); list.push(tag); }
      out.push(`<li>${inline(item[3])}</li>`);
      continue;
    }
    if (!raw.trim()) { flushPara(); closeLists(); continue; }
    closeLists();
    const h = raw.match(/^(#{1,6}) (.*)$/);
    if (h) { flushPara(); out.push(`<h${h[1].length + 2 > 6 ? 6 : h[1].length + 2}>${inline(h[2])}</h${h[1].length + 2 > 6 ? 6 : h[1].length + 2}>`); continue; }
    if (/^---+$/.test(raw.trim())) { flushPara(); out.push("<hr>"); continue; }
    if (raw.startsWith(">")) { flushPara(); out.push(`<blockquote>${inline(raw.replace(/^> ?/, ""))}</blockquote>`); continue; }
    if (/^\|.*\|$/.test(raw.trim())) {
      flushPara();
      if (/^\|( *-+ *\|)+$/.test(raw.trim())) continue;
      out.push(`<div class="md-row">${raw.trim().slice(1, -1).split("|").map((c) => `<span>${inline(c.trim())}</span>`).join("")}</div>`);
      continue;
    }
    para.push(raw);
  }
  if (code !== null) out.push(`<pre><code>${esc(code.join("\n"))}</code></pre>`);
  flushPara();
  closeLists();
  return out.join("");
}

async function runAi() {
  const scope = $("#modal input[name=scope]:checked")?.value;
  if (scope) state.pendingRun = { ...state.pendingRun, onlyNew: scope === "new" };
  // Only a description you typed or changed is sent; unchanged, the copy just read from the site (and saved) is used.
  const field = $("#paste-posting");
  const pasted = field && field.value.trim() && field.value !== field.dataset.loaded ? field.value.trim() : null;
  state.pendingRun = { ...state.pendingRun, postingText: pasted };
  try {
    state.task = await api("api/ai/run", state.pendingRun);
  } catch (e) {
    openModal(`<h2 id="modal-title">Can't start</h2><p class="error">${esc(e.message)}</p>
      <div class="buttons"><button type="button" class="btn" data-act="close">Close</button></div>`);
    return;
  }
  showTaskModal();
  pollTask();
}

function showTaskModal() {
  state.modalView = "task";
  $("#modal").hidden = false;
  renderTask();
}

function renderTask() {
  const t = state.task;
  if (!t || state.modalView !== "task") return;
  const running = t.state === "running";
  const pct = t.total ? Math.round((100 * t.done) / t.total) : 0;
  const head = running ? esc(t.title) + "…" : { done: "Finished", cancelled: "Stopped", failed: "Didn't finish" }[t.state] ?? esc(t.state);
  const summary = running ? "" : `<p>${t.costUsd != null ? `Cost: about <b>$${t.costUsd.toFixed(2)}</b> at list prices.` : ""}
    ${t.failed ? ` ${fmt(t.failed)} failed; run it again to retry just those.` : ""}</p>`;
  $("#modal-box").innerHTML = `
    <h2 id="modal-title">${head}</h2>
    <div class="muted">${esc(t.title)} · ${fmt(t.done)} of ${fmt(t.total)}</div>
    <div class="progress"><i style="width:${pct}%"></i></div>
    ${t.error ? `<p class="error">${esc(t.error)}</p>` : ""}
    ${t.applyError ? `<p class="error">${esc(t.applyError)}</p>` : ""}
    ${summary}
    <div class="log" id="task-log">${esc((t.log || []).join("\n"))}</div>
    <div class="buttons">${running
      ? `<button type="button" class="btn" data-act="hide">Run in background</button><button type="button" class="btn danger" data-act="stop">Stop</button>`
      : `<button type="button" class="btn primary" data-act="close">Close</button>`}</div>`;
  const log = $("#task-log");
  if (log) log.scrollTop = log.scrollHeight;
}

function updateAiStatus() {
  const pill = $("#ai-status");
  const t = state.task;
  if (t?.state === "running") {
    pill.hidden = false;
    pill.textContent = `${t.kind === "titles" ? "Screening titles" : "Analyzing"} · ${t.total ? Math.round((100 * t.done) / t.total) : 0}%`;
  } else {
    pill.hidden = true;
  }
}

let pollTimer;
async function pollTask() {
  clearTimeout(pollTimer);
  try {
    const t = await api("api/ai/task");
    state.task = t.state === "idle" ? null : t;
  } catch { /* try again next tick */ }
  updateAiStatus();
  renderTask();
  const t = state.task;
  if (t?.state === "running") {
    pollTimer = setTimeout(pollTask, 1000);
  } else if (t && state.finishedTaskId !== t.id) {
    // A run just finished: show its results.
    state.finishedTaskId = t.id;
    loadJobs();
    if (state.detail) openDrawer(state.detail.Key);
  }
}

$("#modal").addEventListener("click", async (e) => {
  const el = e.target.closest("[data-act]");
  const act = el?.dataset.act;
  if (act === "close" || act === "hide") closeModal();
  if (act === "open-profile") { closeModal(); openProfile("resume"); }
  if (act === "v-mode") showVersion(state.viewing.kind, state.viewing.id, el.dataset.mode);
  if (act === "v-restore") restoreVersion(el.dataset.kind, el.dataset.id);
  if (act === "v-restore-confirm") restoreVersion(el.dataset.kind, el.dataset.id, true);
  if (act === "run") runAi();
  if (act === "posting-refresh") {
    const field = $("#paste-posting");
    field.value = "";
    field.dataset.loaded = "";
    loadPosting(state.postingKey, true);
  }
  if (act === "posting-mode") {
    const preview = el.dataset.mode === "preview";
    $$(".posting-tabs button").forEach((b) => b.setAttribute("aria-pressed", String(b.dataset.mode === el.dataset.mode)));
    $("#paste-posting").hidden = preview;
    $("#posting-preview").hidden = !preview;
    if (preview) $("#posting-preview").innerHTML = renderMarkdown($("#paste-posting").value) || `<p class="muted">Nothing yet.</p>`;
  }
  if (act === "view-save-confirm") saveView();
  if (act === "view-delete-confirm") deleteView(Number(el.dataset.id));
  if (act === "key-remove-confirm") { closeModal(); settingsCall("api/settings/api-key/remove", {}, "Saved key removed."); }
  if (act === "auto-del-confirm") {
    const id = Number(el.dataset.id);
    closeModal();
    if (auto.editing === id) closeEditor();
    automationCall(`api/automations/${id}/delete`, {}, "Automation deleted.");
  }
  if (act === "stop") {
    try { await api("api/ai/cancel", {}); toast("Stopping after the requests in flight…"); } catch (err) { toast(err.message, true); }
  }
});

$("#modal").addEventListener("change", (e) => {
  if (e.target.name === "scope" && state.plan) $("#plan-sample").innerHTML = sampleList(e.target.value === "new" ? state.plan.onlyNew : state.plan);
});

$("#btn-screen").addEventListener("click", () => startAi({ kind: "titles" }));
$("#btn-analyze").addEventListener("click", () => startAi({ kind: "analyze" }));
$("#ai-status").addEventListener("click", showTaskModal);

async function loadAiInfo() {
  try {
    const p = await api("api/ai/profile");
    $("#btn-profile").classList.toggle("attention", !p.ready);
    $("#btn-profile").title = p.ready ? `Your resume and context (${p.resume}${p.context ? ", " + p.context : ""}): upload, edit, version history`
      : `${p.error} Click to upload your resume.`;
    const note = p.ready ? `Uses ${p.resume}${p.context ? " and " + p.context : ""}.` : p.error;
    $("#btn-screen").setAttribute("aria-description", `Rates job titles not screened yet with ${p.titleModel ?? "Claude"}. ${note}`);
    $("#btn-screen").title = `Rate job titles not screened yet (${p.titleModel ?? "Claude"}). ${note}`;
    $("#btn-analyze").setAttribute("aria-description", `Analyzes every job on your shortlist with ${p.model ?? "Claude"}. ${note}`);
    $("#btn-analyze").title = `Analyze every job on your shortlist (${p.model ?? "Claude"}). ${note}`;
  } catch { /* the buttons explain when clicked */ }
}

// ---------- resume & context ----------

const DRAFT_KEY = "jobscraper.contextDraft";
const KIND_LABEL = { resume: "Resume", context: "Context" };
const ctx = { base: "", sha: null, loaded: false }; // base: the saved text the editor started from
const versionTexts = new Map();

const when = (iso) => new Date(iso).toLocaleString(undefined, { year: "numeric", month: "short", day: "numeric", hour: "numeric", minute: "2-digit" });
const size = (n) => (n < 1024 ? `${fmt(n)} bytes` : n < 1048576 ? `${fmt(Math.round(n / 1024))} KB` : `${(n / 1048576).toFixed(1).replace(/\.0$/, "")} MB`);
const extOf = (name) => (String(name ?? "").match(/\.([a-z0-9]+)$/i)?.[1] ?? "").toLowerCase();
const typeName = (name) => ({ pdf: "PDF", docx: "Word document", md: "Markdown", txt: "Text file" })[extOf(name)] ?? "File";
const fileUrl = (kind, id) => `api/profile/${kind}/versions/${encodeURIComponent(id)}/file`;

function sourceText(v, versions) {
  if (v.source === "restore") {
    const from = versions.find((x) => x.id === v.restoredFrom);
    return from ? `Restored from ${esc(when(from.savedUtc))}` : "Restored";
  }
  return { existing: "Your original file", outside: "Changed outside JobScraper", upload: "Uploaded", edit: "Edited here" }[v.source] ?? esc(v.source);
}

function versionList(kind, versions) {
  if (!versions.length) return `<p class="muted">No versions yet.</p>`;
  return `<ul class="versions">${versions.map((v, i) => `
    <li class="version${v.current ? " current" : ""}" data-kind="${kind}" data-id="${esc(v.id)}">
      <div class="v-main">
        <div><b>${esc(when(v.savedUtc))}</b>${v.current ? ` <span class="badge v-current">Current</span>` : ""}</div>
        <div class="muted">${kind === "resume" ? `${esc(v.fileName)} · ` : ""}${size(v.size)} · ${sourceText(v, versions)}</div>
      </div>
      <div class="v-actions">
        ${v.hasText ? `<button type="button" class="btn ghost sm" data-act="v-view">${versions[i + 1]?.hasText ? "Changes" : "View"}</button>` : ""}
        <a class="btn ghost sm" href="${fileUrl(kind, v.id)}" download>Download</a>
        ${v.current ? "" : `<button type="button" class="btn sm" data-act="v-restore">Restore</button>`}
      </div>
    </li>`).join("")}</ul>`;
}

function openProfile(tab) {
  if (tab) state.profileTab = tab;
  closeDrawer();
  closeAutomation();
  closeCompanies();
  closeSettings();
  $("#profile").hidden = false;
  $("#scrim").hidden = false;
  showProfileTab();
  loadProfileFiles();
  $("#profile").focus();
}

function closeProfile() {
  $("#profile").hidden = true;
  syncScrim();
}

function showProfileTab() {
  const current = state.profileTab || "resume";
  for (const tab of $$("#profile [role=tab]")) {
    const on = tab.dataset.tab === current;
    tab.setAttribute("aria-selected", String(on));
    tab.tabIndex = on ? 0 : -1;
    $("#" + tab.getAttribute("aria-controls")).hidden = !on;
  }
}

async function loadProfileFiles() {
  try {
    state.profile = await api("api/profile");
  } catch (e) {
    $("#resume-body").innerHTML = `<p class="error">${esc(e.message)}</p>`;
    return;
  }
  renderResume();
  applyContext(state.profile.context);
}

// After an upload, edit or restore changed a file.
function profileChanged(result) {
  toast(result.message);
  if (!result.changed) return;
  const notice = $("#profile-notice");
  notice.innerHTML = `<button type="button" class="notice-x" data-act="dismiss-notice" aria-label="Dismiss">&times;</button>
    <b>Your next AI runs use this version.</b> Title matches and analyses already in the table were made with the earlier
    one: Screen new titles and Analyze shortlist will offer to redo them or to do only new jobs, and show the cost first.`;
  notice.hidden = false;
  loadAiInfo();
}

// ----- resume -----

function renderResume() {
  const r = state.profile?.resume;
  if (!r) return;
  const cur = r.versions.find((v) => v.current);
  const busy = Boolean(state.uploading);
  $("#resume-body").innerHTML = `
    <div class="dropzone" id="resume-drop">
      ${cur ? `
        <div class="file-card">
          <div class="file-icon">${esc(extOf(cur.fileName).toUpperCase() || "FILE")}</div>
          <div><b>${esc(cur.fileName)}</b>
            <div class="muted">${typeName(cur.fileName)} · ${size(cur.size)} · in use since ${esc(when(cur.savedUtc))}</div></div>
        </div>`
      : `<p><b>No resume yet.</b> The AI features compare every job against it.</p>`}
      <div class="row-actions">
        <button type="button" class="btn primary" data-act="upload"${busy ? " disabled" : ""}>${busy ? "Uploading…" : cur ? "Upload a new version…" : "Upload your resume…"}</button>
        ${cur ? `<a class="btn" href="${fileUrl("resume", cur.id)}" download>Download</a>` : ""}
      </div>
      <p class="muted small">Or drop a file here: PDF, Word (.docx), Markdown or text, up to ${size(state.profile.maxResumeBytes)}.
        Claude gets a PDF as the document itself, layout included, and the others as text.</p>
    </div>
    ${cur?.hasText ? `<details class="preview" id="resume-preview"><summary>What Claude reads</summary><pre class="doc" id="resume-text">Loading…</pre></details>`
      : cur ? `<p class="muted small">Claude reads the PDF itself: its text, layout and any images.</p>` : ""}
    <h3 class="v-head">Version history</h3>
    ${versionList("resume", r.versions)}`;
}

async function uploadResume(file) {
  if (!file || state.uploading) return;
  if (!["pdf", "docx", "md", "txt"].includes(extOf(file.name))) {
    toast("Upload a PDF, a Word document (.docx), or a Markdown or text file (.md, .txt).", true);
    return;
  }
  const max = state.profile?.maxResumeBytes ?? 10 * 1048576;
  if (file.size > max) {
    toast(`That file is ${size(file.size)}; the limit is ${size(max)}.`, true);
    return;
  }
  state.uploading = true;
  renderResume();
  try {
    // The file itself is the body; the server keeps the name for the version history.
    const res = await fetch("api/profile/resume?name=" + encodeURIComponent(file.name), {
      method: "POST",
      headers: { "X-JobScraper": "1", "Content-Type": "application/octet-stream" },
      body: file,
    });
    const data = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(data.error || `${res.status} ${res.statusText}`);
    state.profile.resume = data.state;
    profileChanged(data);
  } catch (e) {
    toast(e.message, true);
  } finally {
    state.uploading = false;
    renderResume();
  }
}

$("#resume-file").addEventListener("change", (e) => {
  uploadResume(e.target.files[0]);
  e.target.value = "";
});

const hasFiles = (e) => [...(e.dataTransfer?.types ?? [])].includes("Files");
const resumePane = $("#pane-resume");
resumePane.addEventListener("dragover", (e) => {
  if (!hasFiles(e)) return;
  e.preventDefault();
  $("#resume-drop")?.classList.add("over");
});
resumePane.addEventListener("dragleave", (e) => {
  if (!resumePane.contains(e.relatedTarget)) $("#resume-drop")?.classList.remove("over");
});
resumePane.addEventListener("drop", (e) => {
  if (!hasFiles(e)) return;
  e.preventDefault();
  $("#resume-drop")?.classList.remove("over");
  uploadResume(e.dataTransfer.files[0]);
});
// A file dropped anywhere else would make the browser leave the page.
window.addEventListener("dragover", (e) => { if (hasFiles(e)) e.preventDefault(); });
window.addEventListener("drop", (e) => { if (hasFiles(e)) e.preventDefault(); });

// "What Claude reads": loaded when opened.
$("#profile").addEventListener("toggle", async (e) => {
  if (e.target.id !== "resume-preview" || !e.target.open) return;
  const cur = state.profile?.resume.versions.find((v) => v.current);
  if (!cur) return;
  try {
    $("#resume-text").textContent = (await versionText("resume", cur.id)) || "(no text)";
  } catch (err) {
    $("#resume-text").textContent = err.message;
  }
}, true);

// ----- context editor -----

function ctxDirty() {
  return ctx.loaded && $("#ctx-text").value !== ctx.base;
}

// Shows the saved context. Text you're typing is kept unless force is set (after a save or restore).
function applyContext(c, force = false) {
  state.profile.context = c;
  const t = $("#ctx-text");
  const keepTyping = ctx.loaded && !force && ctxDirty();
  ctx.base = c.text ?? "";
  ctx.sha = c.sha ?? null;
  if (!keepTyping && t.value !== ctx.base) t.value = ctx.base;
  const first = !ctx.loaded;
  ctx.loaded = true;
  if (first) restoreDraft();
  t.disabled = !c.enabled;
  $("#ctx-note").textContent = c.note ?? "";
  $("#ctx-note").hidden = !c.note;
  $("#ctx-history").innerHTML = c.enabled ? versionList("context", c.versions) : "";
  updateCtxStatus();
}

function updateCtxStatus() {
  const c = state.profile?.context;
  const text = $("#ctx-text").value;
  const dirty = ctxDirty();
  const status = $("#ctx-status");
  status.textContent = dirty ? "Unsaved changes" : c?.fileName ? `Saved in ${c.fileName}` : "No context file yet";
  status.classList.toggle("dirty", dirty);
  $("#ctx-size").textContent = text.trim()
    ? `${fmt(text.length)} characters, about ${fmt(Math.ceil(text.length / 4))} tokens in every AI request` : "";
  const save = $("#ctx-save");
  save.disabled = !dirty || Boolean(state.savingContext) || !c?.enabled;
  save.textContent = dirty && !text.trim() && c?.fileName ? "Remove the context file" : "Save";
  $("#ctx-discard").hidden = !dirty;
  $("#ctx-example").hidden = Boolean(text.trim()) || !c?.enabled;
  $("#tab-context").textContent = dirty ? "Context •" : "Context";
}

// Unsaved text is kept in the browser, so closing the panel or the page doesn't lose it.
function readDraft() {
  try {
    const d = JSON.parse(localStorage.getItem(DRAFT_KEY) || "null");
    return d && typeof d.text === "string" ? d : null;
  } catch {
    return null;
  }
}

function saveDraft() {
  if (ctxDirty()) localStorage.setItem(DRAFT_KEY, JSON.stringify({ text: $("#ctx-text").value, baseSha: ctx.sha }));
  else localStorage.removeItem(DRAFT_KEY);
  markDraft();
}

function clearDraft() {
  localStorage.removeItem(DRAFT_KEY);
  $("#ctx-draft").hidden = true;
  markDraft();
}

function markDraft() {
  $("#btn-profile").classList.toggle("has-draft", Boolean(readDraft()));
}

function restoreDraft() {
  const d = readDraft();
  const t = $("#ctx-text");
  if (!d) return;
  if (d.text === t.value) {
    clearDraft();
    return;
  }
  if (d.baseSha === ctx.sha) {
    t.value = d.text;
    showDraftNote("Your unsaved changes from last time are back in the editor.");
  } else {
    showDraftNote("You have unsaved changes from before the context file was changed elsewhere.", true);
  }
}

function showDraftNote(message, offer = false) {
  const note = $("#ctx-draft");
  note.innerHTML = esc(message) + (offer
    ? ` <button type="button" class="link" data-act="draft-use">Put them in the editor</button>
        <button type="button" class="link" data-act="draft-discard">Discard them</button>` : "");
  note.hidden = false;
}

async function saveContext() {
  if (!ctxDirty() || state.savingContext) return;
  const sent = $("#ctx-text").value;
  state.savingContext = true;
  updateCtxStatus();
  try {
    const r = await api("api/profile/context", { text: sent, baseSha: ctx.sha });
    const typedSince = $("#ctx-text").value !== sent;
    applyContext(r.state, !typedSince);
    if (typedSince) saveDraft();
    else clearDraft();
    profileChanged(r);
  } catch (e) {
    toast(e.message, true);
  } finally {
    state.savingContext = false;
    updateCtxStatus();
  }
}

let draftTimer;
$("#ctx-text").addEventListener("input", () => {
  updateCtxStatus();
  clearTimeout(draftTimer);
  draftTimer = setTimeout(saveDraft, 300);
});
$("#ctx-text").addEventListener("keydown", (e) => {
  if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "s") {
    e.preventDefault();
    saveContext();
  }
});
$("#ctx-save").addEventListener("click", saveContext);
$("#ctx-discard").addEventListener("click", () => {
  $("#ctx-text").value = ctx.base;
  clearDraft();
  updateCtxStatus();
});
$("#ctx-example").addEventListener("click", async () => {
  try {
    const r = await api("api/profile/context/example");
    if (!r.text) {
      toast("There's no example outline (context.example.md) next to your context file.", true);
      return;
    }
    const t = $("#ctx-text");
    t.value = r.text;
    t.focus();
    updateCtxStatus();
    saveDraft();
  } catch (e) {
    toast(e.message, true);
  }
});

// ----- versions -----

function versionText(kind, id) {
  const key = `${kind}/${id}`;
  if (!versionTexts.has(key)) {
    versionTexts.set(key, api(`api/profile/${kind}/versions/${encodeURIComponent(id)}/text`)
      .then((r) => r.text ?? "")
      .catch((e) => {
        versionTexts.delete(key);
        throw e;
      }));
  }
  return versionTexts.get(key);
}

async function restoreVersion(kind, id, confirmed = false) {
  if (kind === "context" && ctxDirty() && !confirmed) {
    state.modalView = "confirm";
    openModal(`<h2 id="modal-title">Discard your unsaved changes?</h2>
      <p>Restoring this version replaces the text in the editor, including the changes you haven't saved.</p>
      <div class="buttons"><button type="button" class="btn" data-act="close">Keep editing</button>
        <button type="button" class="btn danger" data-act="v-restore-confirm" data-kind="context" data-id="${esc(id)}">Discard them and restore</button></div>`);
    return;
  }
  try {
    const r = await api(`api/profile/${kind}/restore`, { id });
    if (!$("#modal").hidden) closeModal();
    if (kind === "context") {
      clearDraft();
      applyContext(r.state, true);
    } else {
      state.profile.resume = r.state;
      renderResume();
    }
    profileChanged(r);
  } catch (e) {
    toast(e.message, true);
  }
}

// A version's text, or what changed since the version before it.
async function showVersion(kind, id, mode) {
  const versions = state.profile?.[kind]?.versions ?? [];
  const i = versions.findIndex((v) => v.id === id);
  if (i < 0) return;
  const v = versions[i];
  const prev = versions[i + 1]?.hasText ? versions[i + 1] : null;
  mode = prev ? (mode ?? "changes") : "text";
  state.modalView = "version";
  state.viewing = { kind, id };
  if ($("#modal").hidden) openModal(`<h2 id="modal-title">Loading…</h2>`, true);
  let text, before;
  try {
    [text, before] = await Promise.all([versionText(kind, id), prev ? versionText(kind, prev.id) : ""]);
  } catch (e) {
    openModal(`<h2 id="modal-title">Couldn't load that version</h2><p class="error">${esc(e.message)}</p>
      <div class="buttons"><button type="button" class="btn" data-act="close">Close</button></div>`);
    return;
  }
  if (state.modalView !== "version" || state.viewing.id !== id) return; // closed or replaced meanwhile
  openModal(`
    <h2 id="modal-title">${KIND_LABEL[kind]}, ${esc(when(v.savedUtc))}${v.current ? ` <span class="badge v-current">Current</span>` : ""}</h2>
    <div class="muted">${kind === "resume" ? `${esc(v.fileName)} · ` : ""}${size(v.size)} · ${sourceText(v, versions)}</div>
    ${prev ? `<div class="seg" role="group" aria-label="Show">
      <button type="button" data-act="v-mode" data-mode="changes" aria-pressed="${mode === "changes"}">Changes since ${esc(when(prev.savedUtc))}</button>
      <button type="button" data-act="v-mode" data-mode="text" aria-pressed="${mode === "text"}">Full text</button>
    </div>` : ""}
    <div class="viewer">${mode === "changes" ? renderDiff(before, text) : `<pre class="doc">${esc(text) || "(empty)"}</pre>`}</div>
    <div class="buttons">
      <a class="btn" href="${fileUrl(kind, id)}" download>Download</a>
      <span class="spacer"></span>
      <button type="button" class="btn" data-act="close">Close</button>
      ${v.current ? "" : `<button type="button" class="btn primary" data-act="v-restore" data-kind="${kind}" data-id="${esc(id)}">Restore this version</button>`}
    </div>`, true);
}

// Line diff by longest common subsequence: [" ", line] kept, ["-", line] removed, ["+", line] added.
function diffLines(a, b) {
  const n = a.length, m = b.length;
  if (n * m > 4_000_000) return null;
  const lcs = Array.from({ length: n + 1 }, () => new Uint32Array(m + 1));
  for (let i = n - 1; i >= 0; i--)
    for (let j = m - 1; j >= 0; j--)
      lcs[i][j] = a[i] === b[j] ? lcs[i + 1][j + 1] + 1 : Math.max(lcs[i + 1][j], lcs[i][j + 1]);
  const ops = [];
  let i = 0, j = 0;
  while (i < n && j < m) {
    if (a[i] === b[j]) { ops.push([" ", a[i]]); i++; j++; }
    else if (lcs[i + 1][j] >= lcs[i][j + 1]) ops.push(["-", a[i++]]);
    else ops.push(["+", b[j++]]);
  }
  while (i < n) ops.push(["-", a[i++]]);
  while (j < m) ops.push(["+", b[j++]]);
  return ops;
}

function renderDiff(before, after) {
  const lines = (s) => s.replace(/\r\n/g, "\n").split("\n");
  const ops = diffLines(lines(before), lines(after));
  if (!ops) return `<p class="muted">These versions are too long to compare here; see the full text.</p>`;
  const added = ops.filter(([op]) => op === "+").length, removed = ops.filter(([op]) => op === "-").length;
  if (!added && !removed) return `<p class="muted">The text is the same; only the formatting or other parts of the file differ.</p>`;
  const line = ([op, s]) => `<div class="d-line${op === "+" ? " d-add" : op === "-" ? " d-del" : ""}"><span class="d-mark">${op === "+" ? "+" : op === "-" ? "−" : ""}</span>${esc(s)}</div>`;
  const out = [];
  const context = 2;
  for (let i = 0; i < ops.length;) {
    if (ops[i][0] !== " ") {
      out.push(line(ops[i++]));
      continue;
    }
    let j = i;
    while (j < ops.length && ops[j][0] === " ") j++;
    const run = ops.slice(i, j);
    const head = i === 0 ? [] : run.slice(0, context);
    const tail = j === ops.length ? [] : run.slice(-context);
    const hidden = run.length - head.length - tail.length;
    if (hidden >= 3) out.push(...head.map(line), `<div class="d-skip">${fmt(hidden)} unchanged lines</div>`, ...tail.map(line));
    else out.push(...run.map(line));
    i = j;
  }
  return `<p class="muted small">${fmt(added)} line${added === 1 ? "" : "s"} added, ${fmt(removed)} removed.</p><div class="diff">${out.join("")}</div>`;
}

// ----- panel events -----

$("#btn-profile").addEventListener("click", () => openProfile());

$("#profile").addEventListener("click", (e) => {
  const tab = e.target.closest("[role=tab]");
  if (tab) {
    state.profileTab = tab.dataset.tab;
    showProfileTab();
    return;
  }
  const act = e.target.closest("[data-act]")?.dataset.act;
  const item = e.target.closest(".version");
  if (act === "close-profile") closeProfile();
  if (act === "upload") $("#resume-file").click();
  if (act === "dismiss-notice") $("#profile-notice").hidden = true;
  if (act === "v-view" && item) showVersion(item.dataset.kind, item.dataset.id);
  if (act === "v-restore" && item) restoreVersion(item.dataset.kind, item.dataset.id);
  if (act === "draft-use") {
    $("#ctx-text").value = readDraft()?.text ?? $("#ctx-text").value;
    $("#ctx-draft").hidden = true;
    saveDraft();
    updateCtxStatus();
  }
  if (act === "draft-discard") {
    clearDraft();
    updateCtxStatus();
  }
});

$("#profile [role=tablist]").addEventListener("keydown", (e) => {
  if (e.key !== "ArrowLeft" && e.key !== "ArrowRight") return;
  state.profileTab = state.profileTab === "context" ? "resume" : "context";
  showProfileTab();
  $(`#tab-${state.profileTab}`).focus();
});

// ---------- automation: screening and notifications for new jobs ----------

const auto = { data: null, editing: null, formBase: null, notifyActions: null };

async function loadAutomation() {
  try {
    auto.data = await api("api/automation");
  } catch {
    return;
  }
  renderAutomation();
}

function openAutomation() {
  closeDrawer();
  closeCompanies();
  closeProfile();
  closeSettings();
  $("#automation").hidden = false;
  syncScrim();
  loadAutomation();
  loadViews();
  $("#automation").focus();
}

function closeAutomation() {
  $("#automation").hidden = true;
  syncScrim();
}

function syncScrim() {
  $("#scrim").hidden = $("#drawer").hidden && $("#profile").hidden && $("#automation").hidden && $("#settings").hidden && $("#companies-panel").hidden;
}

const dollars = (n) => (n == null ? "" : n < 0.01 ? "under $0.01" : `$${n.toFixed(2)}`);
const SERVICE_NAMES = { homeassistant: "Home Assistant", hass: "Home Assistant (this instance)", ntfy: "ntfy", pushcut: "Pushcut",
  pushover: "Pushover", ifttt: "IFTTT", webhook: "Webhook" };

function renderAutomation() {
  const d = auto.data;
  if (!d) return;
  const a = d.screening;
  const list = d.automations;
  const anyOn = list.some((x) => x.automation.enabled);
  const button = $("#btn-automation");
  button.classList.toggle("on", d.autoScreen || anyOn);
  button.classList.toggle("busy", a.running);
  button.title = [d.autoScreen ? "New titles are screened automatically" : "",
    anyOn ? `${list.filter((x) => x.automation.enabled).length} automation(s) send notifications` : ""]
    .filter(Boolean).join(". ") || "Screen new titles automatically, send notifications about new jobs";
  $("#wh-max").textContent = d.maxSingle;

  // Automatic screening
  $("#auto-screen").checked = d.autoScreen;
  const status = $("#auto-status");
  const waiting = state.stats?.matches?.Unscreened ?? 0;
  let text, warn = false;
  if (!d.autoScreen) {
    text = waiting ? `Off. ${fmt(waiting)} job${waiting === 1 ? " is" : "s are"} waiting for their titles to be screened.` : "Off.";
  } else if (a.running) {
    text = `Screening ${fmt(a.runningTitles)} new title${a.runningTitles === 1 ? "" : "s"} now…`;
  } else if (a.paused || a.lastError) {
    text = a.paused || a.lastError;
    warn = true;
  } else if (a.lastRunUtc) {
    text = `Last run ${ago(a.lastRunUtc)}: ${fmt(a.lastTitles)} title${a.lastTitles === 1 ? "" : "s"}, ${dollars(a.lastCostUsd)}. ` +
      `Today: ${fmt(a.todayTitles)} titles, ${dollars(a.todayCostUsd) || "$0.00"} of the $${a.dailyLimitUsd.toFixed(2)} daily limit.`;
  } else {
    text = waiting ? `On. ${fmt(waiting)} job${waiting === 1 ? " is" : "s are"} waiting; they're screened within a couple of minutes.` : "On. Waiting for new jobs.";
  }
  status.textContent = text;
  status.classList.toggle("warn", warn);

  // The list
  $("#auto-list").innerHTML = list.length ? list.map(({ automation: x, status: st }) => {
    const c = x.criteria;
    const view = x.followView ? state.views.find((v) => v.id === x.viewId) : null;
    const what = x.followView ? `follows the view “${view?.name ?? "?"}”` : !c.matches.length ? "every new job" : c.matches.join(", ");
    const health = !x.enabled ? "Off" : st?.failing ? `<span class="error">Not working: ${esc(st.lastError)}</span>`
      : `On${st?.lastSentUtc ? `, last sent ${esc(ago(st.lastSentUtc))}` : ""}`;
    return `<li class="auto-item${x.enabled ? "" : " off"}" data-id="${x.id}">
      <label class="switch" title="${x.enabled ? "Turn off" : "Turn on"}"><input type="checkbox" data-act="auto-enable"${x.enabled ? " checked" : ""} role="switch"><span class="slider" aria-hidden="true"></span><span class="sr">${esc(x.name)} on</span></label>
      <div class="auto-main">
        <div><b>${esc(x.name)}</b> <span class="muted">· ${esc(SERVICE_NAMES[x.service] ?? x.service)}</span></div>
        <div class="muted small">${esc(what)}${x.followView ? "" : esc(criteriaSummary(c))} · ${fmt(st?.sentTotal ?? 0)} sent · ${health}</div>
      </div>
      <div class="v-actions">
        <button type="button" class="btn sm" data-act="auto-edit">Edit</button>
        <button type="button" class="btn ghost sm" data-act="auto-dup">Duplicate</button>
        <button type="button" class="btn ghost sm danger" data-act="auto-del">Delete</button>
      </div>
    </li>`;
  }).join("") : `<li class="muted">No automations yet. Add one to get notifications about new jobs.</li>`;

  // The open editor keeps what you typed; its status and history follow the saved automation.
  if (auto.editing != null && !$("#auto-editor").hidden) {
    const saved = list.find((x) => x.automation.id === auto.editing);
    if (saved && !webhookDirty()) fillWebhookForm(saved.automation);
    updateWebhookState();
  }
}

function criteriaSummary(c) {
  const parts = [];
  if (c.title) parts.push(`title ${c.title}`);
  if (c.titleNot) parts.push(`not ${c.titleNot}`);
  if (c.company) parts.push(c.company);
  if (c.location) parts.push(c.location);
  if (c.postedWithin != null) parts.push(`posted ≤ ${c.postedWithin}d`);
  if (c.starred === "yes") parts.push("starred");
  if (c.minResumeFit != null) parts.push(`resume ≥ ${c.minResumeFit}`);
  if (c.minContextFit != null) parts.push(`context ≥ ${c.minContextFit}`);
  return parts.length ? ", " + parts.join(", ") : "";
}

function savedAutomation(id) {
  return auto.data?.automations.find((x) => x.automation.id === id);
}

function openEditor(automation) {
  auto.editing = automation?.id ?? null;
  $("#auto-list-card").hidden = true;
  $("#auto-editor").hidden = false;
  $("#wh-result").hidden = true;
  $("#wh-help").hidden = true;
  const blank = { id: 0, name: "", enabled: false, service: "homeassistant", url: "", token: "", userKey: "", notifyAction: "",
    criteria: { ...DEFAULT_FILTER, matches: ["High", "Medium"] }, summary: false, sinceUtc: null, viewId: null, followView: false };
  fillWebhookForm(automation ?? blank);
  $("#wh-head").textContent = automation ? `Edit “${automation.name}”` : "New automation";
  loadHistory();
  $("#wh-name").focus();
}

function closeEditor() {
  auto.editing = null;
  $("#auto-editor").hidden = true;
  $("#auto-list-card").hidden = false;
}

async function loadHistory() {
  const box = $("#wh-recent");
  if (!auto.editing) { box.innerHTML = `<p class="muted">Nothing sent yet.</p>`; return; }
  let rows;
  try { rows = await api(`api/automations/${auto.editing}/history`); } catch { return; }
  box.innerHTML = rows.length ? `<ul class="versions sent-list">${rows.map((r) => `
    <li class="version">
      <div class="v-main">
        <div>${r.match ? `<span class="badge ${matchClass(r.match)}">${esc(r.match)}</span> ` : ""}<button type="button" class="link job-link" data-key="${esc(r.key)}" title="Open this job's details">${esc(r.title)}</button></div>
        <div class="muted">${esc(r.company)} · ${esc(ago(r.at))}${r.ok ? "" : ` · <span class="error">not sent: ${esc(r.error)}</span>`}</div>
      </div>
    </li>`).join("")}</ul>` : `<p class="muted">Nothing sent yet.</p>`;
}

// What each notification service needs, and how to set it up.
const SERVICES = {
  homeassistant: {
    url: "Webhook URL", placeholder: "http://homeassistant.local:8123/api/webhook/…",
    hint: "The URL of a Webhook trigger in a Home Assistant automation.",
  },
  hass: { url: null, action: true, hint: "Calls one of this Home Assistant's notify actions directly; no automation needed in Home Assistant." },
  ntfy: {
    url: "Topic URL", placeholder: "https://ntfy.sh/your-secret-topic", token: "Access token (optional)",
    hint: "The ntfy server and topic your phone subscribes to.",
  },
  pushcut: {
    url: "Webhook URL", placeholder: "https://api.pushcut.io/…/notifications/JobScraper",
    hint: "The webhook URL of a notification you define in Pushcut.",
  },
  pushover: { url: null, user: true, token: "API token", hint: "Your Pushover user key and an application's API token." },
  ifttt: {
    url: "Webhook URL", placeholder: "https://maker.ifttt.com/trigger/job_found/with/key/…",
    hint: "The Webhooks address for your applet's event.",
  },
  webhook: { url: "URL", placeholder: "https://…", hint: "JobScraper POSTs JSON to this address." },
};

const suggestedTopic = "jobscraper-" + [...crypto.getRandomValues(new Uint8Array(9))].map((b) => "abcdefghijkmnpqrstuvwxyz23456789"[b % 32]).join("");

function applyService() {
  const id = $("#wh-service").value, s = SERVICES[id];
  $("#wh-url-field").hidden = !s.url;
  if (s.url) {
    $("#wh-url-label").textContent = s.url;
    $("#wh-url").placeholder = s.placeholder;
  }
  $("#wh-action-field").hidden = !s.action;
  if (s.action) loadNotifyActions();
  $("#wh-user-field").hidden = !s.user;
  $("#wh-token-field").hidden = !s.token;
  if (s.token) $("#wh-token-label").textContent = s.token;
  $("#wh-hint").textContent = s.hint;
  if (!$("#wh-help").hidden) $("#wh-help").innerHTML = helpHtml(id);
}

// Home Assistant's notify actions (only in the Home Assistant app).
async function loadNotifyActions() {
  const sel = $("#wh-action");
  const want = sel.dataset.value ?? sel.value;
  if (!auto.notifyActions) {
    try { auto.notifyActions = await api("api/ha/notify-actions"); } catch (e) { auto.notifyActions = { error: e.message, actions: [] }; }
  }
  const a = auto.notifyActions;
  sel.innerHTML = (a.actions?.length ? "" : `<option value="">${esc(a.error || "No notify actions found")}</option>`) +
    (a.actions ?? []).map((x) => `<option value="${esc(x.id)}">${esc(x.name)}${x.name !== x.id ? ` (${esc(x.id)})` : ""}</option>`).join("");
  if (want && ![...sel.options].some((o) => o.value === want)) sel.add(new Option(want, want));
  sel.value = want || sel.options[0]?.value || "";
  updateWebhookState();
}

function helpHtml(id) {
  const url = $("#wh-url").value.trim();
  const steps = (items) => `<ol>${items.map((i) => `<li>${i}</li>`).join("")}</ol>`;
  switch (id) {
    case "homeassistant":
      return steps([
        "In Home Assistant, go to <b>Settings › Automations &amp; scenes</b> and create a new automation.",
        "Add the <b>Webhook</b> trigger, select <b>Copy URL to clipboard</b>, and paste the address above. Keep <i>Only accessible from the local network</i> on when JobScraper runs on your home network.",
        "Add an action that sends a notification, or open the automation's menu, choose <b>Edit in YAML</b> and paste this, with your phone's notify action:",
      ]) + `<pre class="doc" id="wh-yaml">${esc(haYaml(url))}</pre>
        <p class="small"><button type="button" class="btn sm" data-act="wh-copy">Copy</button>
        <span class="muted">The notification's title is the automation's name (<code>trigger.json.automation</code>), then the job line and details.
        <code>mode: queued</code> makes sure several jobs at once each get their own notification. One Home Assistant automation can serve
        all your JobScraper automations.</span></p>`;
    case "hass":
      return steps([
        "Pick the notify action for your phone (from the Home Assistant Companion app: <code>notify.mobile_app_…</code>), or any other notify action.",
        "Use <b>Send a test</b>. The notification's title is this automation's name; tapping it opens the posting.",
      ]);
    case "ntfy":
      return steps([
        "Install the ntfy app (Android or iPhone) and subscribe to a topic. Anyone who knows a topic's name on ntfy.sh can read it, so use a name that's hard to guess, " +
          `like <code>${suggestedTopic}</code> <button type="button" class="link inline" data-act="ntfy-topic">use it</button>.`,
        "Enter the topic's address above: <code>https://ntfy.sh/</code> followed by the topic name, or your own ntfy server's address.",
        "For a topic that needs a login, create an access token (in the ntfy web app under <b>Account</b>, or <code>ntfy token add</code>) and enter it.",
        "Use <b>Send a test</b>. The notification's title is the automation's name; tapping it opens the posting.",
      ]);
    case "pushcut":
      return steps([
        "In the Pushcut app (iPhone), open <b>Notifications</b> and add one, for example named <i>JobScraper</i>. Its title and text can stay empty: JobScraper fills them in.",
        "Open the notification's webhook options and copy its <b>webhook URL</b>. It looks like <code>https://api.pushcut.io/…/notifications/JobScraper</code>.",
        "Paste it above and use <b>Send a test</b>. Tapping a notification opens the posting.",
      ]);
    case "pushover":
      return steps([
        "Sign in at <b>pushover.net</b> and install the Pushover app on your phone. Copy <b>Your User Key</b> from the dashboard.",
        "Under <b>Your Applications</b>, select <b>Create an Application/API Token</b>, name it <i>JobScraper</i>, and copy its <b>API Token</b>.",
        "Enter both above and use <b>Send a test</b>. Each notification has an <i>Open the posting</i> link.",
      ]);
    case "ifttt":
      return steps([
        "In IFTTT, create an applet. <b>If This</b>: <b>Webhooks › Receive a web request</b>, with an event name such as <code>job_found</code>.",
        "<b>Then That</b>: <b>Notifications › Send a rich notification from the IFTTT app</b>, with Title <code>{{Value1}}</code> (the automation's name), Message <code>{{Value2}}</code> (the job) and Link URL <code>{{Value3}}</code>.",
        "Open <b>ifttt.com/maker_webhooks</b> and select <b>Documentation</b> to see your key. Enter <code>https://maker.ifttt.com/trigger/job_found/with/key/</code> followed by the key above.",
        "Use <b>Send a test</b>. IFTTT's free plan limits how many applets you can have.",
      ]);
    default:
      return steps([
        "JobScraper POSTs JSON to the address: <code>title</code>, <code>message</code> and <code>url</code> ready for a notification, <code>automation</code> (this automation's name) and <code>automationId</code>, plus <code>event</code>, <code>count</code>, <code>job</code> (the best match) and <code>jobs</code> (all of them, with every column).",
        "Any 2xx answer counts as delivered; other answers are retried later.",
      ]);
  }
}

// datetime-local works in local time; the server keeps UTC.
const toLocalInput = (iso) => {
  if (!iso) return "";
  const d = new Date(iso);
  return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
};
const fromLocalInput = (v) => (v ? new Date(v).toISOString() : null);

function followedView() {
  return $("input[name=wh-source]:checked")?.value === "view" ? state.views.find((v) => String(v.id) === $("#wh-view").value) ?? null : null;
}

function readWebhookForm() {
  const view = followedView();
  let criteria, every;
  if (view) {
    // The view's filters, title matches included; the server uses the saved view itself.
    criteria = { ...DEFAULT_FILTER, ...view.filter, posting: "", foundWithin: null };
    every = !criteria.matches?.length || criteria.matches.length === MATCHES.length;
  } else {
    criteria = readFilterEditor("wh-filter");
    every = $("input[name=wh-scope]:checked")?.value === "every";
    criteria.matches = every ? [] : $$("#wh-matches input:checked").map((c) => c.value);
  }
  const service = $("#wh-service").value;
  return {
    id: auto.editing ?? 0,
    name: $("#wh-name").value.trim(),
    enabled: $("#wh-enabled").checked,
    service,
    url: $("#wh-url").value.trim(),
    token: $("#wh-token").value.trim(),
    userKey: $("#wh-user").value.trim(),
    notifyAction: service === "hass" ? $("#wh-action").value : (auto.formAction ?? ""),
    criteria,
    everyNewJob: every,
    summary: $("input[name=wh-mode]:checked")?.value === "summary",
    // Unchanged start time: send it as saved (the field only shows minutes), so the server can tell it wasn't chosen.
    sinceUtc: $("#wh-since").value === toLocalInput(auto.sinceBase) ? auto.sinceBase ?? null : fromLocalInput($("#wh-since").value),
    viewId: view ? view.id : auto.viewId ?? null,
    followView: Boolean(view),
  };
}

function numberOrNull(v) {
  return v === "" || v == null || Number.isNaN(Number(v)) ? null : Number(v);
}

function fillWebhookForm(w) {
  $("#wh-name").value = w.name ?? "";
  $("#wh-enabled").checked = w.enabled;
  $("#wh-service").value = w.service || "homeassistant";
  $("#wh-url").value = w.service === "pushover" ? "" : w.url ?? "";
  $("#wh-token").value = w.token ?? "";
  $("#wh-user").value = w.userKey ?? "";
  $("#wh-action").dataset.value = w.notifyAction ?? "";
  auto.formAction = w.notifyAction ?? "";
  auto.viewId = w.viewId ?? null;
  auto.sinceBase = w.sinceUtc ?? null;
  applyService();
  const c = { ...DEFAULT_FILTER, ...w.criteria };
  const every = !c.matches?.length;
  $(`input[name=wh-scope][value=${every ? "every" : "matches"}]`).checked = true;
  $$("#wh-matches input").forEach((x) => (x.checked = (c.matches ?? []).includes(x.value)));
  $(`input[name=wh-mode][value=${w.summary ? "summary" : "each"}]`).checked = true;
  $("#wh-criteria").innerHTML = filterEditorHtml("wh-filter", c, { noMatches: true });
  $("#wh-since").value = toLocalInput(w.sinceUtc);
  renderViewChoice(Boolean(w.followView));
  auto.formBase = JSON.stringify(readWebhookForm());
  updateWebhookState();
  previewWebhook();
}

// Which jobs: conditions set in the editor, or a saved view the automation follows.
function renderViewChoice(follow) {
  const sel = $("#wh-view");
  const has = state.views.length > 0;
  sel.innerHTML = has ? state.views.map((v) => `<option value="${v.id}"${v.id === auto.viewId ? " selected" : ""}>${esc(v.name)}</option>`).join("")
    : `<option value="">(no saved views yet)</option>`;
  const viewRadio = $("input[name=wh-source][value=view]");
  viewRadio.disabled = !has;
  sel.disabled = !has;
  $("#wh-follow-row").title = has ? "" : "Save a view in the table first (Save as…, next to the saved views list).";
  $(`input[name=wh-source][value=${follow && has ? "view" : "own"}]`).checked = true;
  applySource();
}

function applySource() {
  const view = followedView();
  $("#wh-notify-box").hidden = Boolean(view);
  $("#wh-only-box").hidden = Boolean(view);
  const note = $("#wh-view-note");
  note.hidden = !view;
  if (view) {
    const f = { ...DEFAULT_FILTER, ...view.filter };
    const every = !f.matches?.length || f.matches.length === MATCHES.length;
    const desc = describeFilter({ ...f, matches: [], posting: "", foundWithin: null });
    note.innerHTML = `<b>${every ? "Every new job" : `New jobs whose title match is ${esc(f.matches.join(", "))}`}</b>${desc ? `, ${esc(desc)}` : ""}.<br>` +
      `When you change this view in the table and select <b>Save view</b>, this automation uses the new filters, from that moment on. ` +
      `The view's "still posted" and "found in" choices don't apply: only new jobs that are still posted are sent.`;
  }
}

// Switching from a view to conditions set here starts from a copy of the view's filters.
function sourceChanged(e) {
  if (e.target.name === "wh-source" && e.target.value === "own") {
    const v = state.views.find((x) => String(x.id) === $("#wh-view").value);
    if (v) {
      const f = { ...DEFAULT_FILTER, ...v.filter };
      const every = !f.matches.length || f.matches.length === MATCHES.length;
      $(`input[name=wh-scope][value=${every ? "every" : "matches"}]`).checked = true;
      $$("#wh-matches input").forEach((x) => (x.checked = f.matches.includes(x.value)));
      $("#wh-criteria").innerHTML = filterEditorHtml("wh-filter", f, { noMatches: true });
      auto.viewId = v.id;
      if (!$("#wh-name").value.trim()) $("#wh-name").value = v.name;
    }
  }
  if (e.target.id === "wh-view") auto.viewId = Number(e.target.value) || null;
  applySource();
}

// How many recent jobs the conditions in the form would have matched (whether or not anything was sent).
let previewTimer, previewSeq = 0;
function previewWebhook() {
  clearTimeout(previewTimer);
  previewTimer = setTimeout(async () => {
    const seq = ++previewSeq;
    const f = readWebhookForm();
    const box = $("#wh-preview");
    if (!f.everyNewJob && f.criteria.matches.length === 0) {
      box.textContent = "Pick at least one title match, or choose every new job.";
      return;
    }
    let p;
    try {
      p = await api("api/automations/preview", f);
    } catch {
      return;
    }
    if (seq !== previewSeq) return;
    const waiting = p.waiting ? ` ${fmt(p.waiting)} more meet the other conditions but their titles aren't screened yet.` : "";
    box.innerHTML = `<b>Last ${p.days} days:</b> ${fmt(p.matched)} of the ${fmt(p.found)} jobs found would have been sent.${esc(waiting)}` +
      (p.sample.length ? `<ul>${p.sample.map((s) => `<li>${esc(s)}</li>`).join("")}</ul>` : "");
  }, 350);
}

function webhookDirty() {
  return JSON.stringify(readWebhookForm()) !== auto.formBase;
}

function updateWebhookState() {
  const d = auto.data;
  if (!d || $("#auto-editor").hidden) return;
  const f = readWebhookForm();
  const saved = auto.editing ? savedAutomation(auto.editing) : null;
  const s = saved?.automation, st = saved?.status;
  const dirty = webhookDirty() || !saved;
  $("#wh-save").disabled = !dirty;
  $("#wh-matches").classList.toggle("disabled", f.everyNewJob);
  $$("#wh-matches input").forEach((c) => (c.disabled = f.everyNewJob));

  const el = $("#wh-state");
  el.classList.toggle("dirty", dirty);
  if (!saved) el.textContent = "Not saved yet";
  else if (dirty) el.textContent = "Unsaved changes";
  else if (!s.enabled) el.textContent = "Off.";
  else if (st?.failing) el.textContent = `Not working: ${st.lastError} Trying again ${st.retryAfterUtc ? "at " + clock(st.retryAfterUtc) : "soon"}.`;
  else el.textContent = `On: jobs found since ${new Date(s.sinceUtc).toLocaleString(undefined, { month: "short", day: "numeric", hour: "numeric", minute: "2-digit" })} are sent.${st?.lastSentUtc ? ` Last sent ${ago(st.lastSentUtc)}.` : ""}`;
  el.classList.toggle("error", Boolean(saved && !dirty && s.enabled && st?.failing));

  // Title matches come from screening: without automatic screening they wait for a manual run.
  const note = $("#wh-note");
  const needsScreening = f.enabled && !f.everyNewJob && !d.autoScreen;
  const needsAnalysis = f.enabled && (f.criteria.minResumeFit != null || f.criteria.minContextFit != null || f.criteria.analyzed === true);
  const notes = [];
  if (needsScreening) notes.push("Title matches come from screening. With automatic screening off (above), these notifications " +
    "wait until you click Screen new titles.");
  if (needsAnalysis) notes.push("With an AI fit condition, a job is sent only once it's analyzed (Analyze shortlist or Analyze this " +
    "job); new jobs aren't analyzed automatically.");
  note.hidden = notes.length === 0;
  note.textContent = notes.join(" ");
  if ($("#wh-yaml")) $("#wh-yaml").textContent = haYaml(f.url);
}

function webhookId(url) {
  return (url.match(/\/api\/webhook\/([^/?#]+)/) || [])[1] || "YOUR_WEBHOOK_ID";
}

function haYaml(url) {
  return `alias: JobScraper new jobs
mode: queued
max: 25
triggers:
  - trigger: webhook
    webhook_id: "${webhookId(url)}"
    allowed_methods:
      - POST
    local_only: true
actions:
  - action: notify.mobile_app_YOUR_PHONE
    data:
      title: "{{ trigger.json.automation }}"
      message: "{{ trigger.json.title }}\\n{{ trigger.json.message }}"
      data:
        url: "{{ trigger.json.url }}"
        clickAction: "{{ trigger.json.url }}"`;
}

async function automationCall(path, body, successMessage) {
  try {
    auto.data = await api(path, body);
    renderAutomation();
    if (successMessage) toast(successMessage);
    return auto.data;
  } catch (e) {
    toast(e.message, true);
    return null;
  }
}

$("#btn-automation").addEventListener("click", openAutomation);

$("#auto-screen").addEventListener("change", async (e) => {
  const on = e.target.checked;
  const ok = await automationCall("api/automation/screen", { autoScreen: on },
    on ? "Automatic screening is on: new titles are screened about a minute after they're found." : "Automatic screening is off.");
  if (!ok) e.target.checked = !on;
});

$("#auto-add").addEventListener("click", () => openEditor(null));

$("#auto-list").addEventListener("click", async (e) => {
  const item = e.target.closest(".auto-item");
  const act = e.target.closest("[data-act]")?.dataset.act;
  if (!item || !act) return;
  const id = Number(item.dataset.id);
  const a = savedAutomation(id)?.automation;
  if (act === "auto-edit") openEditor(a);
  if (act === "auto-dup") {
    const r = await automationCall(`api/automations/${id}/duplicate`, {}, "Duplicated. The copy is off until you turn it on.");
    if (r?.saved) openEditor(r.saved);
  }
  if (act === "auto-del") {
    state.modalView = "delete-automation";
    openModal(`<h2 id="modal-title">Delete “${esc(a.name)}”?</h2>
      <p>It stops sending, and its history of sent jobs is deleted. Other automations aren't affected.</p>
      <div class="buttons"><button type="button" class="btn" data-act="close">Keep it</button>
        <button type="button" class="btn danger" data-act="auto-del-confirm" data-id="${id}">Delete</button></div>`);
  }
});
$("#auto-list").addEventListener("change", async (e) => {
  if (e.target.dataset.act !== "auto-enable") return;
  const id = Number(e.target.closest(".auto-item").dataset.id);
  const on = e.target.checked;
  const ok = await automationCall(`api/automations/${id}/enable`, { enabled: on },
    on ? "On: it sends jobs found from now on." : "Off.");
  if (!ok) e.target.checked = !on;
});

$("#wh-form").addEventListener("input", (e) => {
  if (e.target.id === "wh-name" || e.target.closest("#wh-filter") || e.target.id === "wh-url") { updateWebhookState(); previewWebhook(); }
  else updateWebhookState();
});
$("#wh-form").addEventListener("change", (e) => {
  if (e.target.name === "wh-source" || e.target.id === "wh-view") sourceChanged(e);
  if (e.target.id === "wh-service") {
    applyService();
    $("#wh-result").hidden = true;
  }
  if (e.target.id === "wh-action") auto.formAction = e.target.value;
  updateWebhookState();
  previewWebhook();
});
$("#wh-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const f = readWebhookForm();
  if (!f.everyNewJob && f.criteria.matches.length === 0) {
    toast("Pick at least one title match to notify about, or choose every new job.", true);
    return;
  }
  $("#wh-result").hidden = true;
  const r = await automationCall("api/automations", f,
    f.enabled ? "Saved. It sends the jobs that match from its start time on." : "Saved. It's off.");
  if (r?.saved) {
    auto.editing = r.saved.id;
    $("#wh-head").textContent = `Edit “${r.saved.name}”`;
    fillWebhookForm(r.saved);
    loadHistory();
  }
});

$("#wh-test").addEventListener("click", async () => {
  const button = $("#wh-test"), result = $("#wh-result");
  button.disabled = true;
  button.textContent = "Sending…";
  try {
    const f = readWebhookForm();
    const r = await api("api/automations/test", { ...f, name: f.name || "JobScraper test" });
    result.textContent = r.message;
    result.className = "callout" + (r.ok ? "" : " warn");
  } catch (e) {
    result.textContent = e.message;
    result.className = "callout warn";
  } finally {
    result.hidden = false;
    button.disabled = false;
    button.textContent = "Send a test";
  }
});

$("#automation").addEventListener("click", async (e) => {
  const act = e.target.closest("[data-act]")?.dataset.act;
  if (act === "close-automation") closeAutomation();
  if (act === "auto-back") {
    if (webhookDirty() && !confirm("Leave without saving your changes to this automation?")) return;
    closeEditor();
  }
  const jobLink = e.target.closest(".job-link");
  if (jobLink) openDrawer(jobLink.dataset.key);
  if (act === "ntfy-topic") {
    $("#wh-url").value = `https://ntfy.sh/${suggestedTopic}`;
    updateWebhookState();
  }
  if (act === "wh-help") {
    const help = $("#wh-help");
    help.hidden = !help.hidden;
    if (!help.hidden) help.innerHTML = helpHtml($("#wh-service").value);
    e.target.setAttribute("aria-expanded", String(!help.hidden));
    e.target.textContent = help.hidden ? "Show me how" : "Hide";
  }
  if (act === "wh-copy") {
    try {
      await navigator.clipboard.writeText($("#wh-yaml").textContent);
      toast("Copied. Replace YOUR_PHONE with your phone's notify action.");
      return;
    } catch {
      toast("Couldn't copy; select the text and copy it instead.", true);
    }
  }
});

// While the panel is open, keep its status current.
setInterval(() => { if (!$("#automation").hidden) loadAutomation(); }, 5000);

// ---------- settings: API key and AI models ----------

const settings = { data: null, aiBase: null };

async function loadSettings() {
  try { settings.data = await api("api/settings"); } catch { return; }
  renderSettings();
}

function openSettings() {
  closeDrawer();
  closeCompanies();
  closeProfile();
  closeAutomation();
  $("#settings").hidden = false;
  syncScrim();
  loadSettings();
  adz.rows = null;
  loadAdzuna();
  $("#settings").focus();
}

function closeSettings() {
  $("#settings").hidden = true;
  syncScrim();
}

function renderSettings() {
  const d = settings.data;
  if (!d) return;
  const k = d.apiKey;
  const none = k.source === "none";
  // "Home Assistant (this instance)" is offered only in the Home Assistant app.
  $('#wh-service option[value="hass"]').hidden = !d.hassNotify;
  $("#btn-settings").classList.toggle("attention", none);
  $("#btn-settings").title = none ? "Add your Anthropic API key to use the AI features" : "Anthropic API key and AI models";
  const prompt = $("#key-prompt");
  prompt.hidden = !none;
  prompt.innerHTML = "<b>Add your API key</b> to use title screening and job analysis. Paste it below and select <i>Save key</i>." +
    (d.homeAssistant ? "" : " (On this PC you can also sign in with <code>ant auth login</code> instead.)");
  $("#key-status").innerHTML = k.saved
    ? `A key is saved here, ending in <b>…${esc(k.last4)}</b>.${k.source === "settings" ? " It's the one in use." : ""}`
    : none ? "No key is saved here." : `No key is saved here. In use: <b>${sourceHtml(k.sourceText)}</b>.`;
  $("#key-label").textContent = k.saved ? "Replace with a new key" : "API key";
  $("#key-save").textContent = k.saved ? "Replace key" : "Save key";
  $("#key-remove").hidden = !k.saved;
  const order = [
    `<b>${k.saved ? "✓" : "–"}</b> a key saved here`,
    ...(d.homeAssistant ? [`<b>${k.homeAssistantOption ? "✓" : "–"}</b> the Home Assistant app's option`] : []),
    `<b>${k.environment ? "✓" : "–"}</b> the ANTHROPIC_API_KEY environment variable`,
    ...(d.homeAssistant ? [] : [`<b>${k.profile ? "✓" : "–"}</b> an <code>ant auth login</code> sign-in`]),
  ];
  $("#key-order").innerHTML = `Used in this order: ${order.join(", then ")}. In use now: <b>${sourceHtml(k.sourceText)}</b>.`;

  // AI models
  $("#model-list").innerHTML = d.models.map((m) => `<option value="${esc(m)}">`).join("");
  for (const id of ["#ai-title-effort", "#ai-effort"])
    if (!$(id).options.length) $(id).innerHTML = d.efforts.map((e) => `<option value="${e}">${e}</option>`).join("");
  if (!settings.aiBase || !aiDirty()) fillAiForm(d.ai);
  updateAiState();
}

// "your ant auth login sign-in" with the command shown as code.
const sourceHtml = (text) => esc(text).replace("ant auth login", "<code>ant auth login</code>");

function fillAiForm(a) {
  $("#ai-title-model").value = a.titleModel;
  $("#ai-title-effort").value = a.titleEffort;
  $("#ai-model").value = a.model;
  $("#ai-effort").value = a.analysisEffort;
  $("#ai-limit").value = a.autoScreenDailyLimitUsd;
  settings.aiBase = JSON.stringify(readAiForm());
}

function readAiForm() {
  return {
    titleModel: $("#ai-title-model").value.trim(), titleEffort: $("#ai-title-effort").value,
    model: $("#ai-model").value.trim(), analysisEffort: $("#ai-effort").value,
    autoScreenDailyLimitUsd: numberOrNull($("#ai-limit").value),
  };
}

const aiDirty = () => JSON.stringify(readAiForm()) !== settings.aiBase;

function updateAiState() {
  const d = settings.data;
  if (!d) return;
  const dirty = aiDirty();
  $("#ai-save").disabled = !dirty;
  const def = d.defaults;
  const isDefault = JSON.stringify(readAiForm()) === JSON.stringify({ titleModel: def.titleModel, titleEffort: def.titleEffort, model: def.model,
    analysisEffort: def.analysisEffort, autoScreenDailyLimitUsd: def.autoScreenDailyLimitUsd });
  $("#ai-defaults").hidden = isDefault;
  $("#ai-state").textContent = dirty ? "Unsaved changes" : isDefault ? "The defaults from appsettings.json." : "Saved.";
  $("#ai-state").classList.toggle("dirty", dirty);
}

async function settingsCall(path, body, message) {
  try {
    settings.data = await api(path, body);
    renderSettings();
    loadAiInfo();
    if (message) toast(message);
    return true;
  } catch (e) {
    toast(e.message, true);
    return false;
  }
}

$("#btn-settings").addEventListener("click", openSettings);

$("#key-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const input = $("#key-input");
  if (!input.value.trim()) { toast("Paste your API key first.", true); input.focus(); return; }
  const ok = await settingsCall("api/settings/api-key", { key: input.value }, "Key saved. The next AI request uses it.");
  if (ok) { input.value = ""; $("#key-result").textContent = ""; }
});

$("#key-remove").addEventListener("click", () => {
  state.modalView = "remove-key";
  openModal(`<h2 id="modal-title">Remove the saved API key?</h2>
    <p>JobScraper then uses the next source in the list, if there is one; otherwise the AI features stop until you add a key.</p>
    <div class="buttons"><button type="button" class="btn" data-act="close">Keep it</button>
      <button type="button" class="btn danger" data-act="key-remove-confirm">Remove</button></div>`);
});

$("#key-check").addEventListener("click", async () => {
  const button = $("#key-check"), result = $("#key-result");
  const typed = $("#key-input").value.trim();
  button.disabled = true;
  button.textContent = "Checking…";
  result.textContent = "";
  try {
    const r = await api("api/settings/api-key/check", { key: typed || null });
    result.textContent = (typed && r.ok ? "This key works (not saved yet). " : "") + r.message.replace(/^This key works: /, typed ? "It " : "This key works: ");
    result.classList.toggle("error", !r.ok);
  } catch (e) {
    result.textContent = e.message;
    result.classList.add("error");
  } finally {
    button.disabled = false;
    button.textContent = "Check key";
  }
});

$("#ai-form").addEventListener("input", updateAiState);
$("#ai-form").addEventListener("change", updateAiState);
$("#ai-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const ok = await settingsCall("api/settings/ai", readAiForm(), "Saved. The next AI run uses these settings.");
  if (ok) fillAiForm(settings.data.ai);
  updateAiState();
});
$("#ai-defaults").addEventListener("click", () => { fillAiForm(settings.data.defaults); settings.aiBase = ""; updateAiState(); });
$("#settings").addEventListener("click", (e) => {
  if (e.target.closest("[data-act]")?.dataset.act === "close-settings") closeSettings();
});

// ---------- filter editor (export and automations) ----------

// The same conditions as the table's column filters, as a form. opts: { q, found, posting } show those rows.
function filterEditorHtml(id, f, opts = {}) {
  f = { ...DEFAULT_FILTER, matches: [], ...f };
  const sel = (name, value, options) => `<select data-f="${name}">${options.map(([v, l]) =>
    `<option value="${v}"${String(value ?? "") === v ? " selected" : ""}>${l}</option>`).join("")}</select>`;
  const text = (name, value, placeholder = "", list = "") =>
    `<input type="text" data-f="${name}" value="${esc(value)}" placeholder="${placeholder}" autocomplete="off"${list ? ` list="${list}"` : ""}>`;
  const posted = f.postedUnknown ? "unknown" : f.postedWithin == null ? "" : String(f.postedWithin);
  const postedOptions = [["", "any time"], ["0", "today"], ["3", "within 3 days"], ["7", "within 7 days"], ["14", "within 14 days"], ["29", "within 30 days"], ["unknown", "only jobs with no date"]];
  if (posted && !postedOptions.some(([v]) => v === posted)) postedOptions.push([posted, `within ${posted} days`]);
  const found = f.foundWithin == null ? "" : String(f.foundWithin);
  const foundOptions = [["", "any time"], ["1", "in the last 24 hours"], ["3", "in the last 3 days"], ["7", "in the last 7 days"], ["30", "in the last 30 days"]];
  if (found && !foundOptions.some(([v]) => v === found)) foundOptions.push([found, `in the last ${found} days`]);
  return `<div class="crit filter-editor" id="${id}">
    ${opts.q ? `<span class="crit-name">Search</span><div class="crit-wide">${text("q", f.q, "every word must appear somewhere")}</div>` : ""}
    <span class="crit-name">Title</span>
    <label class="crit-field"><span>has any of</span>${text("title", f.title, "e.g. IT, systems, validation")}</label>
    <label class="crit-field"><span>but none of</span>${text("titleNot", f.titleNot, "e.g. intern, contract")}</label>
    <span class="crit-name">Company</span>
    <label class="crit-field"><span>is any of</span>${text("company", f.company, "any company", "companies")}</label>
    <label class="crit-field"><span>but none of</span>${text("companyNot", f.companyNot, "", "companies")}</label>
    <span class="crit-name">Location</span>
    <label class="crit-field"><span>has any of</span>${text("location", f.location, "e.g. remote, Boston, MA")}</label>
    <label class="crit-field"><span>but none of</span>${text("locationNot", f.locationNot, "e.g. India, Germany")}</label>
    ${opts.noMatches ? "" : `<span class="crit-name">Title match</span>
    <div class="crit-wide checks">${MATCHES.map((m) => `<label><input type="checkbox" data-f="matches" value="${m}"${f.matches.includes(m) ? " checked" : ""}>
      <span class="badge ${matchClass(m === "Unscreened" ? "" : m)}">${m}</span></label>`).join("")}<span class="muted small">none ticked: any</span></div>`}
    <span class="crit-name">Posted</span>
    <div class="crit-wide">${sel("posted", posted, postedOptions)}
      <label class="inline-check"><input type="checkbox" data-f="includeUndated"${f.includeUndated ? " checked" : ""}> or no posting date given</label></div>
    ${opts.found ? `<span class="crit-name">Found</span><div class="crit-wide">${sel("foundWithin", found, foundOptions)}</div>` : ""}
    <span class="crit-name">Shortlist</span>
    <div class="crit-wide">${sel("starred", f.starred, [["", "starred or not"], ["yes", "only ★ starred"], ["no", "only not starred"]])}</div>
    <span class="crit-name">AI fit</span>
    <div class="crit-wide">
      ${sel("analyzed", f.analyzed == null ? "" : String(f.analyzed), [["", "analyzed or not"], ["true", "only analyzed"], ["false", "only not analyzed"]])}
      <label class="inline-check">resume fit at least <input type="number" data-f="minResumeFit" min="0" max="100" step="5" placeholder="any" value="${f.minResumeFit ?? ""}"></label>
      <label class="inline-check">context fit at least <input type="number" data-f="minContextFit" min="0" max="100" step="5" placeholder="any" value="${f.minContextFit ?? ""}"></label>
    </div>
    <span class="crit-name">Reviewed</span>
    <div class="crit-wide">${sel("status", f.status, [["", "any"], ["none", "not marked yet"], ["active", "anything but not interested"], ["applied", "applied"], ["rejected", "not interested"]])}</div>
    ${opts.posting ? `<span class="crit-name">Still posted</span><div class="crit-wide">${sel("posting", f.posting, [["", "still posted or not"], ["open", "only still posted"], ["removed", "only no longer posted"]])}</div>` : ""}
  </div>`;
}

function readFilterEditor(id) {
  const root = document.getElementById(id);
  const f = { ...DEFAULT_FILTER, matches: [] };
  if (!root) return f;
  const val = (name) => root.querySelector(`[data-f="${name}"]`)?.value ?? "";
  for (const k of ["q", "title", "titleNot", "company", "companyNot", "location", "locationNot", "starred", "posting", "status"]) f[k] = val(k).trim();
  f.matches = $$('[data-f="matches"]:checked', root).map((c) => c.value);
  setPosted(f, val("posted"));
  f.includeUndated = f.postedWithin != null && Boolean(root.querySelector('[data-f="includeUndated"]')?.checked);
  f.foundWithin = numberOrNull(val("foundWithin"));
  f.analyzed = val("analyzed") === "" ? null : val("analyzed") === "true";
  f.minResumeFit = numberOrNull(val("minResumeFit"));
  f.minContextFit = numberOrNull(val("minContextFit"));
  return f;
}

// ---------- export ----------

const exp = { source: "current", viewId: null, filter: null, columns: "all", picked: null, allColumns: [], tableColumns: [], status: null };

async function openExport() {
  state.modalView = "export";
  if (!exp.allColumns.length) {
    try {
      const c = await api("api/export/columns");
      Object.assign(exp, { allColumns: c.all, tableColumns: c.table });
    } catch (e) { toast(e.message, true); return; }
  }
  await loadViews();
  exp.filter ??= { ...state.f };
  if (exp.viewId == null) exp.viewId = state.viewId ?? state.views[0]?.id ?? null;
  try { exp.status = await api("api/export/settings"); } catch { exp.status = null; }
  renderExport();
}

function exportSpec() {
  const spec = { source: exp.source, columns: exp.columns === "pick" ? exp.picked ?? [] : exp.columns };
  if (exp.source === "current") Object.assign(spec, { filter: state.f, sort: sortParam(),
    name: state.views.find((v) => v.id === state.viewId)?.name });
  if (exp.source === "custom") Object.assign(spec, { filter: exp.filter, sort: sortParam() });
  if (exp.source === "view") spec.viewId = exp.viewId;
  return spec;
}

function renderExport() {
  const views = state.views;
  const s = exp.status;
  const picked = exp.picked ?? exp.tableColumns;
  const radio = (name, value, current, label, disabled = false) =>
    `<label class="radio"><input type="radio" name="${name}" value="${value}"${current === value ? " checked" : ""}${disabled ? " disabled" : ""}> ${label}</label>`;
  openModal(`
    <h2 id="modal-title">Export jobs to CSV</h2>
    <div class="export">
      <fieldset class="field"><legend>Which jobs</legend>
        ${radio("x-source", "current", exp.source, "The table as it is now: its filters and sort")}
        ${radio("x-source", "view", exp.source, `A saved view ${views.length ? `<select id="x-view">${views.map((v) =>
          `<option value="${v.id}"${v.id === exp.viewId ? " selected" : ""}>${esc(v.name)}</option>`).join("")}</select>` : `<span class="muted">(none saved yet)</span>`}`, !views.length)}
        ${radio("x-source", "all", exp.source, "All jobs")}
        ${radio("x-source", "custom", exp.source, "Jobs matching these conditions:")}
        <div id="x-custom"${exp.source === "custom" ? "" : " hidden"}>${filterEditorHtml("x-filter", exp.filter, { q: true, found: true, posting: true })}</div>
      </fieldset>
      <fieldset class="field"><legend>Columns</legend>
        ${radio("x-cols", "all", exp.columns, `All ${fmt(exp.allColumns.length)} columns`)}
        ${radio("x-cols", "table", exp.columns, "The table's columns (title, company, location, dates, title match, fit, link)")}
        ${radio("x-cols", "pick", exp.columns, "Pick columns:")}
        <div class="col-pick" id="x-pick"${exp.columns === "pick" ? "" : " hidden"}>${exp.allColumns.map((c) =>
          `<label><input type="checkbox" value="${esc(c)}"${picked.includes(c) ? " checked" : ""}> ${esc(c)}</label>`).join("")}</div>
      </fieldset>
      <p id="x-plan" class="preview-box small" aria-live="polite">Working out the file…</p>
      <div class="buttons">
        <button type="button" class="btn" data-act="close">Close</button>
        <a class="btn primary" id="x-download" href="#" download>Download CSV</a>
      </div>
      <section class="auto-card x-scheduled">
        <div class="switch-row">
          <div>
            <h3>Keep jobs.csv up to date</h3>
            <p class="muted small">Every ${s?.everyMinutes ?? 10} minutes, when jobs or AI results changed, JobScraper writes every job
              (all columns) to <code>${esc(s?.file ?? "output/jobs.csv")}</code>. Changes you make to that file in Excel aren't read back;
              star jobs here instead.</p>
          </div>
          <label class="switch"><input type="checkbox" id="x-scheduled" role="switch"${s?.enabled ? " checked" : ""}><span class="slider" aria-hidden="true"></span><span class="sr">Keep jobs.csv up to date</span></label>
        </div>
        <p class="muted small" id="x-scheduled-status">${esc(scheduledText(s))}</p>
      </section>
    </div>`, true);
  updateExportPlan();
}

function scheduledText(s) {
  if (!s) return "";
  if (!s.enabled) return "Off.";
  if (s.lastError) return s.lastError;
  return s.lastUtc ? `Last written ${ago(s.lastUtc)}: ${fmt(s.lastRows)} jobs.` : "On. It's written within 10 minutes of the next change.";
}

let planTimer, planSeq = 0;
function updateExportPlan() {
  clearTimeout(planTimer);
  planTimer = setTimeout(async () => {
    const seq = ++planSeq;
    const spec = exportSpec();
    const box = $("#x-plan"), link = $("#x-download");
    if (!box) return;
    try {
      const p = await api("api/export/plan", spec);
      if (seq !== planSeq || !$("#x-plan")) return;
      box.innerHTML = `<b>${fmt(p.count)}</b> job${p.count === 1 ? "" : "s"}, ${fmt(p.columns.length)} column${p.columns.length === 1 ? "" : "s"}, saved as <b>${esc(p.fileName)}</b>`;
      box.classList.remove("error");
      link.href = "api/export?spec=" + encodeURIComponent(JSON.stringify(spec));
      link.setAttribute("download", p.fileName);
      link.classList.remove("disabled");
      link.removeAttribute("aria-disabled");
    } catch (e) {
      if (seq !== planSeq) return;
      box.textContent = e.message;
      box.classList.add("error");
      link.classList.add("disabled");
      link.setAttribute("aria-disabled", "true");
    }
  }, 250);
}

$("#modal").addEventListener("input", (e) => {
  if (state.modalView !== "export") return;
  if (e.target.closest("#x-filter")) { exp.filter = readFilterEditor("x-filter"); updateExportPlan(); }
});
$("#modal").addEventListener("change", async (e) => {
  if (state.modalView !== "export") return;
  const t = e.target;
  if (t.name === "x-source") { exp.source = t.value; $("#x-custom").hidden = exp.source !== "custom"; }
  if (t.id === "x-view") { exp.viewId = Number(t.value); exp.source = "view"; $$('input[name="x-source"]').forEach((r) => (r.checked = r.value === "view")); }
  if (t.name === "x-cols") { exp.columns = t.value; $("#x-pick").hidden = exp.columns !== "pick"; if (t.value === "pick") exp.picked ??= [...exp.tableColumns]; }
  if (t.closest("#x-pick")) exp.picked = $$("#x-pick input:checked").map((c) => c.value);
  if (t.closest("#x-filter")) exp.filter = readFilterEditor("x-filter");
  if (t.id === "x-scheduled") {
    try {
      exp.status = await api("api/export/settings", { enabled: t.checked });
      toast(t.checked ? "jobs.csv is kept up to date again." : "jobs.csv is no longer updated.");
    } catch (err) { t.checked = !t.checked; toast(err.message, true); }
    $("#x-scheduled-status").textContent = scheduledText(exp.status);
    return;
  }
  updateExportPlan();
});
$("#modal").addEventListener("click", (e) => {
  const link = e.target.closest("#x-download");
  if (link && link.classList.contains("disabled")) e.preventDefault();
  else if (link) toast("Downloading… large exports take a few seconds.");
});

$("#btn-export").addEventListener("click", openExport);

// ---------- companies ----------

// The Companies screen: the list (with a summary), one company's details and settings, and adding a company.
const comp = { sel: new Set(), data: null, view: "list", name: null, q: "", show: "all", sort: "name", found: null, busy: false, hand: null };

const PLATFORM_NAMES = { greenhouse: "Greenhouse", lever: "Lever", ashby: "Ashby", workday: "Workday", smartrecruiters: "SmartRecruiters",
  workable: "Workable", bamboohr: "BambooHR", jobvite: "Jobvite", rippling: "Rippling", paylocity: "Paylocity", ukg: "UKG",
  oracle: "Oracle", phenom: "Phenom", teamtailor: "Teamtailor", adzuna: "Adzuna", icims: "iCIMS", "icims-site": "iCIMS (own site)", xml: "Custom (XML)", eightfold: "Eightfold", successfactors: "SuccessFactors", radancy: "Radancy",
  json: "Custom (JSON)", html: "Custom (HTML)", custom: "Custom" };
const platformName = (p) => PLATFORM_NAMES[p] ?? p ?? "Custom";
const SOURCE_NAMES = { shipped: "built in", yours: "your sites folder", app: "added here" };

function openCompanies() {
  closeDrawer();
  closeProfile();
  closeAutomation();
  closeSettings();
  $("#companies-panel").hidden = false;
  syncScrim();
  if (!comp.data) $("#co-view").innerHTML = `<p class="muted">Loading…</p>`;
  loadCompanies();
  $("#companies-panel").focus();
}

// Opens the Companies screen on one company (a job's site). A company that's no longer set up shows the list.
function openCompany(site) {
  Object.assign(comp, { view: "detail", name: site, trial: null, draft: null, wanted: site });
  if (comp.data) renderCompanyDetail();
  openCompanies();
}

function closeCompanies() {
  $("#companies-panel").hidden = true;
  syncScrim();
}

async function loadCompanies() {
  try { comp.data = await api("api/companies"); } catch (e) { $("#co-view").innerHTML = `<p class="error">${esc(e.message)}</p>`; return; }
  loadCompanyStatus();
  if (comp.view === "list") renderCompanyList();
  else if (comp.view === "detail") renderCompanyDetail();
}

const companyByName = (name) => comp.data?.companies.find((c) => c.name.toLowerCase() === String(name).toLowerCase());

function companyStatus(c) {
  if (!c.enabled) return { cls: "off", text: "Off" };
  if (c.worst === "error") return { cls: "error", text: c.error ? "Settings problem" : "Failing" };
  if (c.worst === "paused") return { cls: "warn", text: "Paused" };
  if (c.worst === "dismissed") return { cls: "dismissed", text: "Failing (dismissed)" };
  if (c.worst === "warn") return { cls: "warn", text: "Warning" };
  if (c.worst === "nojobs") return { cls: "nojobs", text: "No jobs posted" };
  if (!c.lastRunUtc) return { cls: "info", text: "Not run yet" };
  return { cls: "ok", text: "OK" };
}

function renderCompanyList() {
  const d = comp.data;
  if (!d) return;
  const s = d.summary;
  const card = (value, label, cls = "") => `<div class="co-card ${cls}"><b>${typeof value === "number" ? fmt(value) : value}</b><span>${label}</span></div>`;
  const problems = d.fileErrors.length ? `<div class="callout warn"><b>Site files that couldn't be read:</b><ul>${d.fileErrors.map((f) =>
    `<li><code>${esc(f.file)}</code>: ${esc(f.message)}</li>`).join("")}</ul></div>` : "";

  let list = d.companies.filter((c) => {
    const q = comp.q.trim().toLowerCase();
    if (q && !`${c.name} ${c.company} ${c.preset ?? ""}`.toLowerCase().includes(q)) return false;
    if (comp.show === "problems") return c.worst === "error" || c.worst === "warn" || c.worst === "paused";
    if (comp.show === "nojobs") return c.worst === "nojobs";
    if (comp.show === "failing") return c.enabled && (c.worst === "error" || c.worst === "dismissed");
    if (comp.show === "off") return !c.enabled;
    if (comp.show === "here") return c.source === "app" || c.changedHere;
    if (comp.show.startsWith("p:")) return (c.preset ?? "custom") === comp.show.slice(2);
    return true;
  });
  const rank = { error: 0, paused: 1, warn: 2, nojobs: 3, info: 4, ok: 5 };
  const by = {
    name: (a, b) => a.company.localeCompare(b.company),
    jobs: (a, b) => (b.jobs?.open ?? 0) - (a.jobs?.open ?? 0),
    new: (a, b) => (b.jobs?.new7d ?? 0) - (a.jobs?.new7d ?? 0),
    high: (a, b) => (b.jobs?.high ?? 0) - (a.jobs?.high ?? 0),
    problems: (a, b) => rank[a.worst] - rank[b.worst] || a.company.localeCompare(b.company),
    run: (a, b) => String(b.lastRunUtc ?? "").localeCompare(String(a.lastRunUtc ?? "")),
  }[comp.sort];
  list = [...list].sort(by);

  const platforms = s.platforms.map((p) => `<button type="button" class="chip" data-act="co-platform" data-p="${esc(p.preset)}"
    aria-pressed="${comp.show === "p:" + p.preset}">${esc(platformName(p.preset))} <b>${fmt(p.count)}</b></button>`).join("");

  $("#co-view").innerHTML = `
    <div class="co-cards">
      ${card(s.companies, `companies · ${fmt(s.on)} on${s.off ? `, ${fmt(s.off)} off` : ""}`)}
      ${card(s.jobs, `jobs found · ${fmt(s.open)} still posted`)}
      ${card(s.new24h, `new in 24 hours · ${fmt(s.new7d)} in 7 days`)}
      ${card(s.high, "High title matches")}
      ${card(s.applied, `applied · ${fmt(s.analyzed)} analyzed`)}
      ${card(s.failing, `failing${s.failing ? ` · <button type="button" class="link inline" data-act="co-dismiss-all" title="Take them off the red dot until they work again">dismiss</button>` : ""}${s.dismissed ? ` · ${fmt(s.dismissed)} dismissed` : ""}`, s.failing ? "bad" : "")}
      ${card(s.noJobs, "with no jobs posted right now")}
      ${s.paused ? card(s.paused, "paused (their platform refused)", "warnc") : ""}
      ${card(s.ranToday, "checked in the last 24 hours")}
    </div>
    <div class="co-platforms">${platforms}</div>
    ${pausesHtml(s.pauses)}
    ${problems}
    <div class="co-tools">
      <input type="search" id="co-q" placeholder="Find a company" value="${esc(comp.q)}" aria-label="Find a company">
      <select id="co-show" aria-label="Show">
        <option value="all">All companies</option><option value="problems">With problems</option><option value="nojobs">No jobs posted</option><option value="failing">Failing</option>
        <option value="off">Turned off</option><option value="here">Added or changed here</option>
        ${comp.show.startsWith("p:") ? `<option value="${esc(comp.show)}">${esc(platformName(comp.show.slice(2)))}</option>` : ""}
      </select>
      <select id="co-sort" aria-label="Sort">
        <option value="name">Sort by name</option><option value="problems">Problems first</option><option value="jobs">Most jobs posted</option>
        <option value="new">Most new (7 days)</option><option value="high">Most High matches</option><option value="run">Last checked</option>
      </select>
      <span class="spacer"></span>
      <button type="button" class="btn" data-act="co-schedule">Schedule</button>
      <button type="button" class="btn primary" data-act="co-add">Add a company</button>
    </div>
    <p class="muted small">${fmt(list.length)} of ${fmt(d.companies.length)} shown. Select a company for its settings, problems and jobs; tick several to turn them on or off together.</p>
    ${comp.sel.size ? `<div class="callout co-selbar"><b>${fmt(comp.sel.size)} selected</b>
      <button type="button" class="btn sm" data-act="co-batch-on">Turn on</button>
      <button type="button" class="btn sm" data-act="co-batch-off">Turn off</button>
      <button type="button" class="btn ghost sm" data-act="co-batch-dismiss">Dismiss their errors</button>
      <button type="button" class="link" data-act="co-sel-clear">Clear</button></div>` : ""}
    <table class="co-table">
      <thead><tr><th class="co-check"><input type="checkbox" data-act="co-sel-all" aria-label="Select all shown"${list.length && list.every((c) => comp.sel.has(c.name)) ? " checked" : ""}></th><th>Company</th><th>Status</th><th class="num">Posted</th><th class="num">New 7d</th><th class="num">High</th><th class="num">All jobs</th><th>Last checked</th><th>Next</th></tr></thead>
      <tbody>${list.map((c) => {
        const st = companyStatus(c);
        const issue = c.issues.find((i) => i.level !== "info");
        return `<tr class="co-row${c.enabled ? "" : " off"}${comp.sel.has(c.name) ? " selected" : ""}" data-name="${esc(c.name)}" tabindex="0">
          <td class="co-check"><input type="checkbox" data-act="co-sel" aria-label="Select ${esc(c.company)}"${comp.sel.has(c.name) ? " checked" : ""}></td>
          <td><b>${esc(c.company)}</b>${c.company !== c.name ? ` <span class="muted small">(${esc(c.name)})</span>` : ""}
            <span class="tag">${esc(platformName(c.preset))}</span>${c.source === "app" ? `<span class="tag">added here</span>` : c.changedHere ? `<span class="tag">changed here</span>` : ""}
            ${issue ? `<div class="co-issue ${issue.level}">${esc(issue.text)}</div>` : ""}</td>
          <td><span class="dot ${st.cls}"></span>${st.text}</td>
          <td class="num">${fmt(c.jobs?.open ?? 0)}</td><td class="num">${fmt(c.jobs?.new7d ?? 0)}</td><td class="num">${fmt(c.jobs?.high ?? 0)}</td>
          <td class="num">${fmt(c.jobs?.jobs ?? 0)}</td>
          <td>${c.lastRunUtc ? esc(ago(c.lastRunUtc)) + (c.run?.found != null && !c.run.failures ? `<div class="muted small">${fmt(c.run.found)} listed</div>` : "") : `<span class="muted">never</span>`}</td>
          <td class="muted">${c.runRequested ? "now" : c.nextRunUtc ? esc(whenNext(c.nextRunUtc)) : "—"}</td></tr>`;
      }).join("") || `<tr><td colspan="9" class="muted">No companies match.</td></tr>`}</tbody>
    </table>
    ${d.employers.length ? `<section class="section"><h3>Employers found through job searches (${fmt(d.employers.length)})</h3>
      <p class="muted small">Companies whose jobs came only through Adzuna, not set up as companies. Open one for its jobs, its careers page
        (Claude can find it), and to add it as a company: its own site then replaces Adzuna's copies of its jobs.</p>
      <table class="co-table"><thead><tr><th>Employer</th><th class="num">Posted</th><th class="num">All jobs</th><th>Last new job</th><th>Careers page</th></tr></thead><tbody>
        ${d.employers.slice(0, comp.allEmployers ? 1000 : 25).map((e) => `<tr class="em-row" data-employer="${esc(e.name)}" tabindex="0"><td><b>${esc(e.name)}</b> <span class="tag via">via ${esc(e.via)}</span></td>
          <td class="num">${fmt(e.open)}</td><td class="num">${fmt(e.jobs)}</td><td>${e.lastFoundUtc ? esc(ago(e.lastFoundUtc)) : "—"}</td>
          <td>${e.careersUrl ? `<a href="${esc(e.careersUrl)}" target="_blank" rel="noopener" class="small">${esc(new URL(e.careersUrl).host)}</a>` : `<span class="muted small">not known yet</span>`}</td></tr>`).join("")}
      </tbody></table>
      ${d.employers.length > 25 && !comp.allEmployers ? `<button type="button" class="link" data-act="co-all-employers">Show all ${fmt(d.employers.length)}</button>` : ""}</section>` : ""}
    ${d.deleted.length ? `<section class="section"><h3>Deleted companies</h3>
      <p class="muted small">Not checked. Their jobs stay in the list. Restore one to check it again with its original settings.</p>
      <ul class="co-deleted">${d.deleted.map((x) => `<li>${esc(x.company)}${x.company !== x.name ? ` <span class="muted small">(${esc(x.name)})</span>` : ""}
        <span class="muted small">· ${fmt(x.jobs)} jobs</span>
        <button type="button" class="link inline" data-act="co-restore" data-name="${esc(x.name)}">Restore</button></li>`).join("")}</ul></section>` : ""}
    ${d.orphans.length ? `<section class="section"><h3>Jobs from companies no longer set up</h3>
      <p class="muted small">Their jobs stay in the list. Add the company again under the same name to check it again.</p>
      <ul>${d.orphans.map((o) => `<li>${esc(o.site)}: ${fmt(o.jobs)} jobs (${fmt(o.open)} still posted)</li>`).join("")}</ul></section>` : ""}`;
  $("#co-show").value = comp.show;
  $("#co-sort").value = comp.sort;
}

// Platforms that refused JobScraper and are being left alone for a while.
function pausesHtml(pauses) {
  return (pauses || []).map((p) => `<div class="callout warn"><b>${esc(p.platform)} is refusing JobScraper</b>
    (${esc(p.reason)}). Its ${fmt(p.companies)} compan${p.companies === 1 ? "y isn't" : "ies aren't"} checked until
    <b>${esc(new Date(p.untilUtc).toLocaleString(undefined, { month: "short", day: "numeric", hour: "numeric", minute: "2-digit" }))}</b>,
    then they're checked again, slowly.${p.botCheck ? ` If the bot check answers again right away, the pause doubles (up to a day).
    These blocks usually lift on their own when the platform sees fewer requests.` : ""}</div>`).join("");
}

function whenNext(iso) {
  const ms = new Date(iso) - Date.now();
  if (ms <= 60000) return "soon";
  const m = Math.round(ms / 60000);
  return m < 60 ? `in ${m} min` : m < 48 * 60 ? `in ${Math.round(m / 60)} h` : `in ${Math.round(m / 1440)} days`;
}

function showCompany(name) {
  comp.view = "detail";
  comp.name = name;
  comp.trial = null;
  comp.runs = { name, list: null, lastRun: undefined, open: null, detail: null };
  renderCompanyDetail();
  $("#companies-panel").scrollTop = 0;
}

function renderCompanyDetail() {
  const c = companyByName(comp.name);
  if (!c) {
    if (comp.wanted && comp.data && comp.wanted === comp.name)
      toast(`“${comp.name}” isn't set up anymore (it was deleted or its file removed). Its jobs stay in the list.`);
    comp.wanted = null;
    comp.view = "list";
    renderCompanyList();
    return;
  }
  comp.wanted = null;
  const st = companyStatus(c);
  const j = c.jobs ?? {};
  const r = c.run;
  const where = c.source === "app" ? "Added on this screen" + (c.changedHere ? "" : "")
    : `From ${c.source === "yours" ? "your sites folder" : "the built-in sites"}${c.file ? `: <code>${esc(c.file)}</code>` : ""}` +
      (c.changedHere ? ". Changed on this screen (these settings replace the file's)" : "");
  const fact = (label, value) => `<div><span class="muted small">${label}</span><div>${value}</div></div>`;
  const draft = comp.draft?.name === c.name ? comp.draft.json : c.json;
  $("#co-view").innerHTML = `
    <p><button type="button" class="link" data-act="co-back">‹ All companies</button></p>
    <h3 style="margin:0 0 4px"><span class="dot ${st.cls}"></span>${esc(c.company)} <span class="tag">${esc(platformName(c.preset))}</span></h3>
    ${c.careersUrl ? `<p class="small">Careers site: <a href="${esc(c.careersUrl)}" target="_blank" rel="noopener">${esc(c.careersUrl)}</a></p>` : ""}
    ${c.worst === "error" && c.run?.failures ? `<p class="small"><button type="button" class="link inline" data-act="co-dismiss">Dismiss this error</button>
      <span class="muted">(takes it off the red dot until it works again)</span></p>` : ""}
    <p class="muted small">${where}.</p>
    ${c.issues.map((i) => `<div class="co-issue ${i.level}">${esc(i.text)}</div>`).join("")}
    <div class="co-actions">
      <label class="switch" title="${c.enabled ? "Turn off" : "Turn on"}"><input type="checkbox" id="co-enabled" role="switch"${c.enabled ? " checked" : ""}><span class="slider" aria-hidden="true"></span><span class="sr">Check this company for jobs</span></label>
      <span>${c.enabled ? "Checked for jobs" : "Not checked (turned off)"}</span>
      <span class="spacer"></span>
      <button type="button" class="btn sm" data-act="co-run"${c.enabled && !c.error ? "" : " disabled"}>${c.runRequested ? "Starting…" : "Check now"}</button>
      <button type="button" class="btn sm" data-act="co-jobs"${j.jobs ? "" : " disabled"}>Show its jobs</button>
      ${c.source !== "app" && c.changedHere ? `<button type="button" class="btn ghost sm" data-act="co-remove">Undo changes made here</button>` : ""}
      <button type="button" class="btn ghost sm danger" data-act="co-delete">Delete company</button>
    </div>
    <section class="section"><h3>Jobs</h3><div class="co-grid">
      ${fact("Still posted", fmt(j.open ?? 0))}${fact("All found", fmt(j.jobs ?? 0))}${fact("New in 24 hours / 7 days", `${fmt(j.new24h ?? 0)} / ${fmt(j.new7d ?? 0)}`)}
      ${fact("High title matches", fmt(j.high ?? 0))}${fact("Applied / analyzed", `${fmt(j.applied ?? 0)} / ${fmt(j.analyzed ?? 0)}`)}
      ${fact("Last new job", j.lastFoundUtc ? esc(ago(j.lastFoundUtc)) : "—")}
      ${j.companies > 1 ? fact("Companies in its listing", fmt(j.companies)) : ""}
    </div></section>
    <section class="section"><h3>Checking</h3><div class="co-grid">
      ${fact("Every", c.intervalMinutes % 60 === 0 ? `${fmt(c.intervalMinutes / 60)} hours` : `${fmt(c.intervalMinutes)} minutes`)}
      ${fact("Last checked", c.lastRunUtc ? esc(new Date(c.lastRunUtc).toLocaleString()) : "never")}
      ${fact("Next", c.runRequested ? "within a minute" : c.nextRunUtc ? esc(new Date(c.nextRunUtc).toLocaleString()) : "—")}
      ${r ? fact("Last run", r.failures ? `<span class="co-issue error">failed</span>` : `${fmt(r.found)} jobs listed${r.listed > r.found ? ` (${fmt(r.listed)} before its filters)` : ""}, ${fmt(r.added)} new`) : ""}
      ${r?.ms != null ? fact("Took", `${(r.ms / 1000).toFixed(1)} s`) : ""}
      ${r?.lastOkUtc ? fact("Last worked", esc(ago(r.lastOkUtc))) : ""}
      ${r?.error ? fact("Last error", `<span class="small">${esc(r.error)}${r.errorUtc ? ` <span class="muted">(${esc(ago(r.errorUtc))})</span>` : ""}</span>`) : ""}
    </div></section>
    <section class="section"><h3>Run log</h3>
      <p class="muted small">Each check: what it found or why it failed. Select a run for the jobs it added, or for what it tried and the error.</p>
      <div id="co-runs">${runsHtml()}</div>
    </section>
    <section class="section"><h3>Settings</h3>
      <p class="muted small">The site's settings, as in a site file: usually a <code>preset</code> (the job platform) and its <code>vars</code>.
        You can also set <code>intervalMinutes</code> (how often it's checked: at most twice a day), <code>filters</code> (e.g. <code>{"titleInclude": ["software"]}</code>)
        and anything the preset has. Saving keeps them in JobScraper's database${c.source === "app" ? "" : "; the file isn't changed"}.
        ${presetHint(c.preset)}</p>
      <textarea id="co-json" class="co-json" spellcheck="false" aria-label="Settings (JSON)">${esc(draft)}</textarea>
      <div class="co-actions">
        <button type="button" class="btn primary sm" data-act="co-save">Save settings</button>
        <button type="button" class="btn sm" data-act="co-test">Try these settings</button>
        <span class="muted small">Trying reads the site once and saves nothing.</span>
      </div>
      <div id="co-trial" class="co-trial">${comp.trial ? trialHtml(comp.trial) : ""}</div>
    </section>`;
  loadRuns(c);
}

// ---------- a company's run log ----------

/** Loads the run log when the company changes or has run since it was loaded. */
async function loadRuns(c) {
  const runs = comp.runs;
  if (!runs || runs.name !== c.name || runs.lastRun === (c.lastRunUtc ?? null) || runs.loading) return;
  runs.loading = true;
  try {
    const r = await api("api/companies/runs?name=" + encodeURIComponent(c.name));
    if (comp.runs !== runs) return;
    runs.list = r.runs;
    runs.lastRun = c.lastRunUtc ?? null;
    runs.error = null;
  } catch (e) {
    runs.error = e.message;
  } finally {
    runs.loading = false;
  }
  if (comp.view === "detail" && comp.runs === runs) $("#co-runs").innerHTML = runsHtml();
}

const runWhen = (utc) => new Date(utc).toLocaleString([], { month: "short", day: "numeric", hour: "numeric", minute: "2-digit" });

function runsHtml() {
  const runs = comp.runs;
  if (!runs?.list) return runs?.error ? `<p class="error small">${esc(runs.error)}</p>` : `<p class="muted small">Loading…</p>`;
  if (!runs.list.length) return `<p class="muted small">No runs recorded yet. Runs are logged from version 1.0.10 on; the next check shows here.</p>`;
  return `<ul class="run-log">${runs.list.map((x) => {
    const open = runs.open === x.id;
    const summary = x.ok
      ? `${fmt(x.found)} jobs${x.listed > x.found ? ` <span class="muted">(${fmt(x.listed)} listed)</span>` : ""}${x.complete === false ? ` <span class="muted">(page limit)</span>` : ""} · ` +
        (x.added ? `<b>${fmt(x.added)} new</b>` : `<span class="muted">no new</span>`)
      : `<span class="run-err">${esc(shortError(x.error))}</span>`;
    const cls = !x.ok ? "fail" : x.found === 0 ? "warn" : "ok";
    return `<li class="run ${cls}${open ? " open" : ""}">
      <button type="button" class="run-row" data-act="co-run-open" data-id="${x.id}" aria-expanded="${open}">
        <span class="dot ${cls === "fail" ? "error" : cls === "warn" ? "warn" : ""}"></span>
        <span class="run-when" title="${esc(x.startedUtc)}">${esc(runWhen(x.startedUtc))}</span>
        <span class="run-what">${summary}</span>
        <span class="run-ms muted">${x.ms != null ? `${(x.ms / 1000).toFixed(1)} s` : ""}</span>
      </button>
      ${open ? `<div class="run-detail">${runDetailHtml(x)}</div>` : ""}
    </li>`;
  }).join("")}</ul>`;
}

/** The first line of an error, without the long URL the scraper adds. */
const shortError = (e) => (e ?? "failed").split("\n")[0].replace(/ from https?:\/\/\S+/, "");

function runDetailHtml(x) {
  const d = comp.runs.detail;
  if (!d || d.run.id !== x.id) return `<p class="muted small">Loading…</p>`;
  if (d.error) return `<p class="error small">${esc(d.error)}</p>`;
  const steps = d.log
    ? `<details class="run-steps"${x.ok ? "" : " open"}><summary>${x.ok ? "What it did" : "What it tried"}</summary><pre class="log">${esc(d.log)}</pre></details>`
    : `<p class="muted small">${x.ok ? "Its step-by-step log is kept only for the last few successful runs." : ""}</p>`;
  if (!x.ok) return `<div class="callout warn">${esc(x.error ?? "Failed")}</div>${steps}`;
  const jobs = d.jobs.length
    ? `<ul class="run-jobs">${d.jobs.map((j) => `<li>
        <button type="button" class="link job-link" data-key="${esc(j.key)}" title="Open this job's details">${esc(j.title)}</button>
        ${j.titleMatch ? `<span class="badge ${matchClass(j.titleMatch)}">${esc(j.titleMatch)}</span>` : ""}
        <span class="muted small">${esc(j.location ?? "")}</span>
        ${j.url ? `<a class="small" href="${esc(j.url)}" target="_blank" rel="noopener" title="Open the posting">↗</a>` : ""}</li>`).join("")}</ul>
       ${d.more ? `<p class="muted small">Showing the first ${fmt(d.jobs.length)} of ${fmt(x.added)}.</p>` : ""}`
    : x.added
      ? `<p class="muted small">${fmt(x.added)} new jobs, no longer in the list.</p>`
      : `<p class="muted small">No new jobs: everything it found was already in the list.</p>`;
  return `<p class="small"><b>${x.added ? `${fmt(x.added)} new ${x.added === 1 ? "job" : "jobs"}` : "Nothing new"}</b>
    <span class="muted">· ${fmt(x.found)} found${x.listed > x.found ? `, ${fmt(x.listed)} before the site's filters` : ""}${x.complete === false ? ", stopped at the page limit" : ""}
    · ${esc(new Date(x.startedUtc).toLocaleString())}</span></p>${jobs}${steps}`;
}

async function toggleRun(id) {
  const runs = comp.runs;
  if (runs.open === id) { runs.open = null; $("#co-runs").innerHTML = runsHtml(); return; }
  runs.open = id;
  runs.detail = null;
  $("#co-runs").innerHTML = runsHtml();
  let d;
  try { d = await api("api/companies/runs/" + id); } catch (e) { d = { run: { id }, error: e.message }; }
  if (comp.runs !== runs || runs.open !== id) return;
  runs.detail = d;
  $("#co-runs").innerHTML = runsHtml();
}

function presetHint(preset) {
  const p = comp.data?.presets.find((x) => x.name === preset);
  return p?.hint ? `<br><b>${esc(platformName(p.name))}:</b> ${esc(p.hint)}` : "";
}

function trialHtml(t) {
  if (t.pending) return `<p class="muted">Reading the site…</p>`;
  if (!t.ok) return `<div class="callout warn">Didn't work: ${esc(t.error ?? "unknown error")}</div>`;
  return `<div class="callout${t.jobs ? "" : " warn"}"><b>${t.jobs ? `Works: ${t.complete ? "" : "at least "}${fmt(t.jobs)} jobs` : esc(t.error)}</b>
    <span class="muted small">(${(t.ms / 1000).toFixed(1)} s)</span>
    ${t.sample.length ? `<ul class="sample">${t.sample.map((x) => `<li>${esc(x)}</li>`).join("")}</ul>` : ""}</div>`;
}

async function companyCall(path, body, done) {
  try {
    const r = await api(path, body);
    if (done) toast(typeof done === "function" ? done(r) : done);
    await loadCompanies();
    return r;
  } catch (e) {
    toast(e.message, true);
    return null;
  }
}

// ---------- adding a company ----------

function showAddCompany() {
  comp.view = "add";
  comp.found = null;
  comp.hand = null;
  renderAddCompany();
  $("#co-name").focus();
}

function renderAddCompany() {
  const presets = comp.data?.presets ?? [];
  const f = comp.found;
  $("#co-view").innerHTML = `
    <p><button type="button" class="link" data-act="co-back">‹ All companies</button></p>
    <h3 style="margin:0 0 8px">Add a company</h3>
    <div class="co-grid">
      <label class="field"><span>Careers page or job board URL</span>
        <input type="url" id="co-url" autocomplete="off" placeholder="https://acme.com/careers" value="${esc(comp.addUrl ?? "")}"></label>
      <label class="field"><span>Company name <span class="muted">(optional with a URL: taken from the page)</span></span>
        <input type="text" id="co-name" maxlength="100" autocomplete="off" value="${esc(comp.addName ?? "")}"></label>
    </div>
    <label class="inline-check small"><input type="checkbox" id="co-use-ai"${comp.useAi === false ? "" : " checked"}>
      If no known job platform works, have Claude work out how to read the page (one request, usually a few cents)</label>
    <div class="co-actions">
      <button type="button" class="btn primary" data-act="co-diagnose" data-add="1"${comp.busy ? " disabled" : ""}>Diagnose and add</button>
      <button type="button" class="btn" data-act="co-diagnose" data-add="0"${comp.busy ? " disabled" : ""}>Just diagnose</button>
    </div>
    <p class="muted small"><b>Diagnose and add</b> looks into the careers page: what it's built with, the job board it embeds or
      links to (Greenhouse, Workday, Paylocity, iCIMS…), where a script sends it, and things like jobs shown only after cookies are
      accepted. Each board found is tried; the company is added when one works, came from the company's own page and lists jobs,
      and isn't set up already. Otherwise you choose below. With no known platform, Claude can write settings from the page,
      tried the same way.</p>
    <p class="muted small">No careers page? <button type="button" class="link inline" data-act="co-find"${comp.busy ? " disabled" : ""}>Guess from the name</button>
      (tries it as a Greenhouse, Lever and Ashby board, free) ·
      <button type="button" class="link inline" data-act="co-find-ai"${comp.busy ? " disabled" : ""}>Find with AI</button>
      (Claude searches the web for the job board, a few cents) ·
      <button type="button" class="link inline" data-act="co-hand">Set it up by hand</button></p>
    <div id="co-found">${f ? foundHtml(f) : ""}</div>
    <div id="co-handbox">${comp.hand ? handHtml(presets) : ""}</div>`;
}

// A diagnosis: the verdict, what was looked at, notes about the page, then each way found (with its evidence and trial).
function diagnosisHtml(f) {
  const cls = { added: "", ready: "", exists: "", choose: " warn", none: " warn" }[f.outcome] ?? "";
  const open = f.added ? ` <button type="button" class="link inline" data-act="co-open" data-name="${esc(f.added)}">Open its page</button>` : "";
  return `<div class="callout${cls}"><b>${esc(f.verdict)}</b>${open}
      ${f.aiCostUsd != null ? `<div class="muted small">Claude: ${esc(dollars(f.aiCostUsd) || "under $0.01")}</div>` : ""}</div>
    <section class="section"><h3>What was looked at</h3><ol class="co-steps">${f.steps.map((s) => `<li>${esc(s)}</li>`).join("")}</ol></section>
    ${f.notes.length ? `<section class="section"><h3>About the page</h3><ul class="co-steps">${f.notes.map((n) => `<li>${esc(n)}</li>`).join("")}</ul></section>` : ""}
    ${f.candidates.length ? `<section class="section"><h3>Ways to read its jobs</h3>${foundHtml(f, true)}</section>` : ""}`;
}

async function diagnose(add) {
  readAddInputs();
  if (!comp.addUrl) { toast("Enter the address of the company's careers page.", true); $("#co-url").focus(); return; }
  comp.useAi = $("#co-use-ai")?.checked ?? true;
  comp.busy = true;
  comp.found = { pending: "Looking into the page, trying what's found…" + (comp.useAi ? " (with Claude, if needed, up to a couple of minutes)" : "") };
  renderAddCompany();
  try {
    const r = await api("api/companies/diagnose", { url: comp.addUrl, company: comp.addName, useAi: comp.useAi, add });
    comp.found = { ...r, diag: true };
    if (!comp.addName) { comp.addName = r.company; comp.nameAuto = true; } // cleared again when the URL changes
    if (r.added) { toast(`Added “${r.added}”.`); loadCompanies(); }
  } catch (e) {
    comp.found = null;
    toast(e.message, true);
  } finally {
    comp.busy = false;
    if (comp.view === "add") renderAddCompany();
  }
}

function foundHtml(f, inDiagnosis = false) {
  if (f.pending) return `<p class="muted">${esc(f.pending)}</p>`;
  if (f.diag && !inDiagnosis) return diagnosisHtml(f);
  const ai = f.ai ? `<div class="callout small">${f.careersUrl ? `Careers page: <a href="${esc(f.careersUrl)}" target="_blank" rel="noopener">${esc(f.careersUrl)}</a><br>` : ""}
    ${f.boards?.length ? `Claude found: ${f.boards.map((b) => `${esc(b.platform)} <span class="muted">(${esc(b.url)})</span>`).join("; ")}<br>` : ""}
    ${f.notes ? `${esc(f.notes)}<br>` : ""}<span class="muted">Cost: ${esc(dollars(f.costUsd) || "unknown")} (${esc(f.model)})</span></div>` : "";
  if (!f.candidates.length) return ai + `<div class="callout warn">No job board found. Paste the URL of the page that lists the jobs and try again, or set it up by hand.</div>`;
  return ai + `<ul class="co-cands">${f.candidates.map((c, i) => {
    const vars = c.source === "ai-template" ? "settings written from the page" : Object.entries(c.vars).map(([k, v]) => `${esc(k)}: <code>${esc(v)}</code>`).join(", ");
    const good = c.trial.ok && c.trial.jobs > 0;
    const how = c.evidence ?? { url: "from the URL", page: "linked from the page", guess: "guessed from the name", ai: "found by Claude" }[c.source] ?? c.source;
    return `<li class="co-cand${good ? " ok" : ""}">
      <b>${esc(c.source === "ai-template" ? "Custom settings" : platformName(c.preset))}</b> · ${vars}
      <div class="muted small">${esc(how)}</div>
      ${c.alreadyAs ? `<div class="callout small">Already set up as <button type="button" class="link inline" data-act="co-open" data-name="${esc(c.alreadyAs)}">${esc(c.alreadyAs)}</button>.</div>` : ""}
      ${trialHtml(c.trial)}
      ${c.source === "ai-template" ? `<details><summary class="small">The settings</summary><pre class="co-json small">${esc(c.json)}</pre></details>` : ""}
      <div class="co-actions"><button type="button" class="btn sm${good && !c.alreadyAs ? " primary" : ""}" data-act="co-add-cand" data-i="${i}"${c.trial.ok && !c.alreadyAs && !(f.added) ? "" : " disabled"}>Add this</button>
        <button type="button" class="btn ghost sm" data-act="co-edit-cand" data-i="${i}">Adjust by hand</button></div>
      ${c.source === "guess" && good ? `<p class="muted small">A guessed name can belong to another company with the same name: check the jobs above are theirs.</p>` : ""}
    </li>`;
  }).join("")}</ul>`;
}

function handHtml(presets) {
  const h = comp.hand;
  const p = presets.find((x) => x.name === h.preset);
  const vars = p ? [...p.needs, ...p.optional] : [];
  return `<section class="section"><h3>Set it up by hand</h3>
    <div class="co-grid">
      <label class="field"><span>Job platform</span><select id="co-preset">
        ${presets.map((x) => `<option value="${esc(x.name)}"${x.name === h.preset ? " selected" : ""}>${esc(platformName(x.name))}</option>`).join("")}
        <option value="__json"${h.preset === "__json" ? " selected" : ""}>Other: write the settings (JSON)</option></select></label>
      ${vars.map((v) => `<label class="field"><span>${esc(v)}${p.optional.includes(v) ? ` <span class="muted">(optional)</span>` : ""}</span>
        <input type="text" class="co-var" data-var="${esc(v)}" value="${esc(h.vars[v] ?? "")}" autocomplete="off"></label>`).join("")}
    </div>
    ${p?.hint ? `<p class="muted small">${esc(p.hint)}</p>` : ""}
    <label class="field"><span>Settings (JSON)</span><textarea id="co-hand-json" class="co-json" spellcheck="false">${esc(handJson())}</textarea></label>
    <div class="co-actions"><button type="button" class="btn sm" data-act="co-hand-test">Try it</button>
      <button type="button" class="btn primary sm" data-act="co-hand-add">Add</button></div>
    <div id="co-hand-trial">${h.trial ? trialHtml(h.trial) : ""}</div></section>`;
}

function handJson() {
  const h = comp.hand;
  if (h.preset === "__json" || h.json != null) return h.json ?? JSON.stringify({ name: comp.addName || "", company: comp.addName || "", type: "json",
    request: { url: "https://example.com/api/jobs" }, items: "jobs", fields: { id: "id", title: "title", location: "location", url: "url" } }, null, 2);
  const vars = Object.fromEntries(Object.entries(h.vars).filter(([, v]) => v.trim() !== "").map(([k, v]) => [k, v.trim()]));
  return JSON.stringify({ name: comp.addName || "", company: comp.addName || "", preset: h.preset, vars }, null, 2);
}

function readAddInputs() {
  comp.addName = $("#co-name")?.value.trim() ?? comp.addName;
  comp.addUrl = $("#co-url")?.value.trim() ?? comp.addUrl;
}

async function findBoard(ai) {
  readAddInputs();
  if (!comp.addName) { toast("Enter the company's name first.", true); $("#co-name").focus(); return; }
  comp.busy = true;
  comp.found = { pending: ai ? "Claude is searching the web for the job board, then each one found is tried… (up to a couple of minutes)"
    : "Looking for the job board and trying what's found…" };
  renderAddCompany();
  try {
    const r = await api(ai ? "api/companies/find-ai" : "api/companies/find", { company: comp.addName, url: comp.addUrl });
    comp.found = { ...r, ai };
  } catch (e) {
    comp.found = null;
    toast(e.message, true);
  } finally {
    comp.busy = false;
    if (comp.view === "add") renderAddCompany();
  }
}

async function addCompany(json) {
  const r = await companyCall("api/companies", { json }, (x) => `Added “${x.saved}”. It's checked for jobs within a minute.`);
  if (r) { comp.addName = comp.addUrl = ""; showCompany(r.saved); }
}

// Unsaved edits to a company's settings survive the screen's refresh.
$("#companies-panel").addEventListener("input", (e) => {
  if (e.target.id === "co-json" && comp.name) comp.draft = { name: comp.name, json: e.target.value };
});

$("#companies-panel").addEventListener("click", async (e) => {
  const job = e.target.closest(".job-link");
  if (job) {
    // A job from the run log opens over this screen; closing it comes back here.
    $("#drawer").classList.add("over");
    openDrawer(job.dataset.key);
    return;
  }
  const t = e.target.closest("[data-act]");
  const act = t?.dataset.act;
  const row = e.target.closest("tr.co-row");
  if (!act && row) { showCompany(row.dataset.name); return; }
  if (!act) return;
  const c = comp.name ? companyByName(comp.name) : null;
  if (act === "close-companies") closeCompanies();
  if (act === "co-back") { comp.view = "list"; comp.draft = null; comp.employer = null; renderCompanyList(); }
  if (act === "co-add") showAddCompany();
  if (act === "co-run-open") await toggleRun(Number(t.dataset.id));
  if (act === "co-platform") { const v = "p:" + t.dataset.p; comp.show = comp.show === v ? "all" : v; renderCompanyList(); }
  if (act === "co-run" && c) await companyCall("api/companies/run", { name: c.name }, `Checking “${c.company}” within a minute. Its results show here when it's done.`);
  if (act === "co-jobs" && c) {
    Object.assign(state, { f: { ...DEFAULT_FILTER, matches: [], site: c.name }, viewId: null });
    closeCompanies();
    reload();
  }
  if (act === "co-delete" && c) {
    const msg = c.source === "app"
      ? `Delete “${c.company}”? It's no longer checked and its settings are gone. The jobs already found stay in the list.`
      : `Delete “${c.company}”? It's no longer checked. The jobs already found stay in the list, and you can restore it from the end of the Companies list.`;
    if (!confirm(msg)) return;
    const r = await companyCall("api/companies/delete", { name: c.name }, `Deleted “${c.company}”.`);
    if (r) { comp.view = "list"; comp.draft = null; renderCompanyList(); }
  }
  if (act === "co-restore") {
    const name = t.dataset.name;
    const r = await companyCall("api/companies/restore", { name }, "Restored. It's checked again within a minute.");
    if (r) showCompany(name);
  }
  if (act === "co-remove" && c) {
    const msg = `Undo the changes made here to “${c.company}”? It goes back to the settings in ${c.file ?? "its file"}.`;
    if (!confirm(msg)) return;
    const r = await companyCall("api/companies/remove", { name: c.name }, (x) => x.result === "removed" ? "Removed." : "Back to the file's settings.");
    if (r?.result === "removed") { comp.view = "list"; renderCompanyList(); }
  }
  if (act === "co-save" && c) {
    const json = $("#co-json").value;
    comp.draft = { name: c.name, json };
    const r = await companyCall("api/companies", { name: c.name, json }, "Settings saved. They're used from the next check.");
    if (r) comp.draft = null;
    renderCompanyDetail();
  }
  if (act === "co-test") {
    comp.draft = c ? { name: c.name, json: $("#co-json").value } : null;
    comp.trial = { pending: true };
    $("#co-trial").innerHTML = trialHtml(comp.trial);
    try { comp.trial = await api("api/companies/test", { json: $("#co-json").value }); } catch (err) { comp.trial = { ok: false, error: err.message }; }
    if (comp.view === "detail") $("#co-trial").innerHTML = trialHtml(comp.trial);
  }
  if (act === "co-diagnose") diagnose(t.dataset.add === "1");
  if (act === "co-open") { comp.view = "detail"; comp.name = t.dataset.name; await loadCompanies(); }
  if (act === "co-find") findBoard(false);
  if (act === "co-find-ai") findBoard(true);
  if (act === "co-add-cand") await addCompany(comp.found.candidates[Number(t.dataset.i)].json);
  if (act === "co-edit-cand" || act === "co-hand") {
    readAddInputs();
    const cand = act === "co-edit-cand" ? comp.found.candidates[Number(t.dataset.i)] : null;
    const known = cand && (comp.data?.presets ?? []).some((p) => p.name === cand.preset);
    comp.hand = cand && !known
      ? { preset: "__json", vars: {}, json: cand.json, trial: null }
      : { preset: cand?.preset ?? comp.data?.presets[0]?.name ?? "__json", vars: { ...(cand?.vars ?? {}) }, json: null, trial: null };
    renderAddCompany();
    $("#co-handbox").scrollIntoView({ behavior: "smooth", block: "start" });
  }
  if (act === "co-hand-test") {
    comp.hand.json = $("#co-hand-json").value;
    comp.hand.trial = { pending: true };
    $("#co-hand-trial").innerHTML = trialHtml(comp.hand.trial);
    try { comp.hand.trial = await api("api/companies/test", { json: comp.hand.json }); } catch (err) { comp.hand.trial = { ok: false, error: err.message }; }
    $("#co-hand-trial").innerHTML = trialHtml(comp.hand.trial);
  }
  if (act === "co-hand-add") await addCompany($("#co-hand-json").value);
});

$("#companies-panel").addEventListener("keydown", (e) => {
  const row = e.target.closest("tr.co-row");
  if (row && e.key === "Enter") showCompany(row.dataset.name);
  if ((e.target.id === "co-url" || e.target.id === "co-name") && e.key === "Enter") { if ($("#co-url").value.trim()) diagnose(true); else findBoard(false); }
});

$("#companies-panel").addEventListener("input", (e) => {
  if (e.target.id === "co-q") {
    comp.q = e.target.value;
    clearTimeout(comp.qTimer);
    comp.qTimer = setTimeout(() => { renderCompanyList(); const q = $("#co-q"); q.focus(); q.setSelectionRange(q.value.length, q.value.length); }, 200);
  }
  if (e.target.classList.contains("co-var")) {
    comp.hand.vars[e.target.dataset.var] = e.target.value;
    comp.hand.json = null;
    $("#co-hand-json").value = handJson();
  }
  if (e.target.id === "co-hand-json") comp.hand.json = e.target.value;
  if (e.target.id === "co-url" && comp.nameAuto) { $("#co-name").value = ""; comp.nameAuto = false; }
  if (e.target.id === "co-name") comp.nameAuto = false;
  if (e.target.id === "co-name" || e.target.id === "co-url") readAddInputs();
});

$("#companies-panel").addEventListener("change", async (e) => {
  if (e.target.id === "co-show") { comp.show = e.target.value; renderCompanyList(); }
  if (e.target.id === "co-sort") { comp.sort = e.target.value; renderCompanyList(); }
  if (e.target.id === "co-preset") {
    comp.hand = { preset: e.target.value, vars: {}, json: null, trial: null };
    renderAddCompany();
  }
  if (e.target.id === "co-enabled") {
    const c = companyByName(comp.name);
    const on = e.target.checked;
    const r = await companyCall("api/companies/enable", { name: c.name, enabled: on }, on ? `“${c.company}” is checked for jobs again.` : `“${c.company}” is turned off.`);
    if (!r) e.target.checked = !on;
    renderCompanyDetail();
  }
});

$("#btn-companies").addEventListener("click", openCompanies);

// While the screen is open, keep its runs current.
setInterval(() => { if (!$("#companies-panel").hidden && comp.view !== "add") loadCompanies(); }, 15000);


// ---------- settings: Adzuna ----------

const adz = { data: null, rows: null };

async function loadAdzuna() {
  try { adz.data = await api("api/settings/adzuna"); } catch { return; }
  if (!adz.rows) adz.rows = adz.data.searches.searches.map((s) => ({ ...s }));
  renderAdzuna();
}

function renderAdzuna() {
  const d = adz.data;
  if (!d) return;
  const k = d.key;
  $("#az-status").innerHTML = k.source === "None"
    ? `<span class="muted">No Adzuna key yet.</span>`
    : `Using <b>${esc(k.sourceText)}</b> (app ${esc(k.appId ?? "")}, key ending ${esc(k.keyLast4 ?? "")}).` +
      (k.saved && k.homeAssistantOptionSet ? ` <span class="muted">The Home Assistant option is set too; the key saved here wins.</span>` : "");
  $("#az-remove").hidden = !k.saved;
  const s = d.searches;
  if (!adz.rows.length) adz.rows.push({ what: "", exclude: "", where: "", distance: null });
  const countries = d.countries.map((c) => `<option value="${c}"${c === s.country ? " selected" : ""}>${c.toUpperCase()}</option>`).join("");
  $("#az-searches").innerHTML = `
    <h4 style="margin:14px 0 6px">Searches</h4>
    <div class="co-grid">
      <label class="field"><span>Country</span><select id="az-country">${countries}</select></label>
      <label class="field"><span>Jobs posted in the last</span><select id="az-days">
        ${[7, 14, 30, 60].map((n) => `<option value="${n}"${n === s.days ? " selected" : ""}>${n} days</option>`).join("")}</select></label>
    </div>
    <table class="co-table az-table"><thead><tr><th>Keywords</th><th>Leave out</th><th>Place</th><th>Within (km)</th><th></th></tr></thead><tbody>
      ${adz.rows.map((r, i) => `<tr data-i="${i}">
        <td><input type="text" class="az-f" data-f="what" value="${esc(r.what ?? "")}" placeholder="quality assurance"></td>
        <td><input type="text" class="az-f" data-f="exclude" value="${esc(r.exclude ?? "")}" placeholder="intern"></td>
        <td><input type="text" class="az-f" data-f="where" value="${esc(r.where ?? "")}" placeholder="Boston"></td>
        <td><input type="number" class="az-f" data-f="distance" min="1" max="500" value="${r.distance ?? ""}" style="width:6em"></td>
        <td><button type="button" class="link" data-act="az-del" data-i="${i}" title="Remove this search">✕</button></td></tr>`).join("")}
    </tbody></table>
    <div class="ctx-bar">
      <button type="button" class="link" data-act="az-add"${adz.rows.length >= 10 ? " disabled" : ""}>+ Add a search</button>
      <span id="az-saved" class="ctx-status" aria-live="polite">${s.exists ? `Saved as the company <button type="button" class="link inline" data-act="az-open">${esc(d.site)}</button>${s.enabled ? "" : " (turned off)"}.` : ""}</span>
      <span class="spacer"></span>
      <button type="button" class="btn primary" data-act="az-save-searches"${k.source === "None" ? " disabled title=\"Add the app ID and key first\"" : ""}>Save searches</button>
    </div>
    <p class="muted small">Each search reads up to 50 of its newest jobs twice a day (up to 250 every 3 days), so a few searches stay
      well within Adzuna's free allowance. Keywords: every word must appear; Leave out: none may.</p>`;
}

$("#az-key-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  try {
    adz.data = await api("api/settings/adzuna/key", { appId: $("#az-id").value, appKey: $("#az-key").value });
    $("#az-id").value = $("#az-key").value = "";
    $("#az-result").textContent = "Saved.";
    renderAdzuna();
  } catch (err) { $("#az-result").textContent = err.message; }
});
$("#az-check").addEventListener("click", async () => {
  $("#az-result").textContent = "Checking…";
  try {
    const r = await api("api/settings/adzuna/key/check", { appId: $("#az-id").value, appKey: $("#az-key").value, country: $("#az-country")?.value });
    $("#az-result").textContent = r.message;
    $("#az-result").classList.toggle("error", !r.ok);
  } catch (err) { $("#az-result").textContent = err.message; }
});
$("#az-remove").addEventListener("click", async () => {
  if (!confirm("Remove the Adzuna key saved here? Adzuna searches stop until a key is added again (or the Home Assistant option is set).")) return;
  try { adz.data = await api("api/settings/adzuna/key/remove", {}); renderAdzuna(); } catch (err) { toast(err.message, true); }
});
$("#adzuna-card").addEventListener("input", (e) => {
  const f = e.target.closest(".az-f");
  if (!f) return;
  const r = adz.rows[Number(f.closest("tr").dataset.i)];
  r[f.dataset.f] = f.dataset.f === "distance" ? (f.value === "" ? null : Number(f.value)) : f.value;
});
$("#adzuna-card").addEventListener("click", async (e) => {
  const act = e.target.closest("[data-act]")?.dataset.act;
  if (act === "az-add") { adz.rows.push({ what: "", exclude: "", where: "", distance: null }); renderAdzuna(); }
  if (act === "az-del") { adz.rows.splice(Number(e.target.dataset.i), 1); renderAdzuna(); }
  if (act === "az-open") { closeSettings(); openCompany(adz.data.site); }
  if (act === "az-save-searches") {
    try {
      adz.data = await api("api/settings/adzuna/searches", { country: $("#az-country").value, days: Number($("#az-days").value), searches: adz.rows });
      adz.rows = adz.data.searches.searches.map((s) => ({ ...s }));
      renderAdzuna();
      toast("Searches saved. Adzuna is checked within a minute.");
    } catch (err) { toast(err.message, true); }
  }
});


// ---------- the check schedule ----------

const sched = { data: null, edit: null };
const platformColor = (p) => { let h = 0; for (const c of p) h = (h * 31 + c.charCodeAt(0)) >>> 0; return `hsl(${h % 360} 55% 45%)`; };
const hm = (d) => d.toLocaleTimeString(undefined, { hour: "numeric", minute: "2-digit" });
const mins = (m) => m == null ? "—" : m >= 90 ? `${(m / 60).toFixed(m >= 600 ? 0 : 1)} h` : `${Math.round(m)} min`;

async function showSchedule() {
  comp.view = "schedule";
  $("#co-view").innerHTML = `<p class="muted">Loading…</p>`;
  try { sched.data = await api("api/schedule"); } catch (e) { $("#co-view").innerHTML = `<p class="error">${esc(e.message)}</p>`; return; }
  renderSchedule();
}

function renderSchedule() {
  const d = sched.data;
  if (!d) return;
  const now = new Date(d.nowUtc);
  const start = new Date(now); start.setMinutes(0, 0, 0);
  const hours = Array.from({ length: 25 }, (_, i) => new Date(start.getTime() + i * 3600000));
  const byHour = new Map(hours.map((h) => [h.getTime(), []]));
  const later = [];
  for (const it of d.items) {
    const t = new Date(it.nextUtc); const h = new Date(t); h.setMinutes(0, 0, 0);
    (byHour.get(h.getTime()) ?? later).push(it);
  }
  const chip = (it) => `<span class="sch-chip${it.pausedUntil ? " paused" : ""}" draggable="true" data-name="${esc(it.name)}"
      style="border-left-color:${platformColor(it.platform)}" title="${esc(it.company)} · ${esc(it.platform)} · ${hm(new Date(it.nextUtc))}${it.pausedUntil ? " · platform paused" : ""}">
      <b>${hm(new Date(it.nextUtc))}</b> ${esc(it.company)}</span>`;
  const warn = (p) => p.closestMinutes != null && p.closestMinutes < p.minGapMinutes;
  $("#co-view").innerHTML = `
    <p><button type="button" class="link" data-act="co-back">‹ All companies</button></p>
    <h3 style="margin:0 0 4px">Check schedule</h3>
    <p class="muted small">Companies on the same job platform are checked as far apart as their number allows: a platform's companies
      share its check interval evenly, and a company that comes due right after another one on its platform waits until they're apart
      (half the spacing, at most 15 minutes). Drag a check to another hour, or select it to pick a time.
      ${fmt(d.next24h)} checks in the next 24 hours.</p>
    <div class="co-actions"><button type="button" class="btn sm" data-act="sch-spread" title="Even out every platform's checks from now">Spread out</button>
      <span class="spacer"></span><button type="button" class="btn ghost sm" data-act="sch-refresh">Refresh</button></div>
    <div id="sch-edit">${sched.edit ? scheduleEditHtml() : ""}</div>
    <table class="co-table"><thead><tr><th>Platform</th><th class="num">Companies</th><th>Every</th><th>Spacing</th><th>Closest upcoming</th></tr></thead><tbody>
      ${d.platforms.map((p) => `<tr><td><span class="sch-dot" style="background:${platformColor(p.platform)}"></span>${esc(p.platform)}${p.pausedUntil ? ` <span class="co-issue warn">paused until ${hm(new Date(p.pausedUntil))}</span>` : ""}</td>
        <td class="num">${fmt(p.companies)}</td><td>${mins(p.intervalMinutes)}</td><td>${p.companies > 1 ? mins(p.spacingMinutes) : "—"}</td>
        <td${warn(p) ? ` class="co-issue warn" title="Closer than ${mins(p.minGapMinutes)}: the later one will wait"` : ""}>${p.companies > 1 ? mins(p.closestMinutes) : "—"}</td></tr>`).join("")}
    </tbody></table>
    <section class="section"><h3>Next 24 hours</h3>
      <div class="sch-hours">${hours.map((h) => `<div class="sch-hour" data-hour="${h.getTime()}">
        <div class="sch-label">${h.toLocaleString(undefined, { weekday: h.getDate() !== now.getDate() ? "short" : undefined, hour: "numeric" })}</div>
        <div class="sch-chips">${(byHour.get(h.getTime()) ?? []).sort((a, b) => a.nextUtc.localeCompare(b.nextUtc)).map(chip).join("")}</div></div>`).join("")}</div>
      ${later.length ? `<p class="muted small">${fmt(later.length)} more later (checked less often).</p>` : ""}
    </section>`;
}

function scheduleEditHtml() {
  const it = sched.data.items.find((x) => x.name === sched.edit);
  if (!it) return "";
  const local = (iso) => { const t = new Date(iso); return new Date(t.getTime() - t.getTimezoneOffset() * 60000).toISOString().slice(0, 16); };
  return `<div class="callout"><b>${esc(it.company)}</b> <span class="muted small">(${esc(it.platform)}, every ${mins(it.intervalMinutes)})</span>
    <div class="co-actions"><label class="inline-check">Next check <input type="datetime-local" id="sch-at" value="${local(it.nextUtc)}"></label>
      <button type="button" class="btn sm primary" data-act="sch-move">Move</button>
      <button type="button" class="btn sm" data-act="sch-now">Check now</button>
      <button type="button" class="btn ghost sm" data-act="sch-open">Its page</button>
      <button type="button" class="link" data-act="sch-close">Close</button></div>
    <p class="muted small">Its later checks follow from the new time. Moving it close to another ${esc(it.platform)} check makes one of them wait.</p></div>`;
}

async function scheduleMove(name, atIso) {
  const btn = $("[data-act=sch-move]");
  if (btn) { btn.disabled = true; btn.textContent = "Moving…"; }
  try {
    const r = await api("api/schedule/move", { name, at: atIso });
    sched.data = r.state;
    toast(`${sched.data.items.find((x) => x.name === name)?.company ?? name}: next check ${hm(new Date(r.moved))}.`);
    renderSchedule();
  } catch (e) { toast(e.message, true); }
}

$("#companies-panel").addEventListener("dragstart", (e) => {
  const c = e.target.closest(".sch-chip");
  if (c) e.dataTransfer.setData("text/plain", c.dataset.name);
});
$("#companies-panel").addEventListener("dragover", (e) => { if (e.target.closest(".sch-hour")) { e.preventDefault(); e.target.closest(".sch-hour").classList.add("over"); } });
$("#companies-panel").addEventListener("dragleave", (e) => e.target.closest(".sch-hour")?.classList.remove("over"));
$("#companies-panel").addEventListener("drop", (e) => {
  const row = e.target.closest(".sch-hour");
  if (!row) return;
  e.preventDefault();
  row.classList.remove("over");
  const name = e.dataTransfer.getData("text/plain");
  const it = sched.data?.items.find((x) => x.name === name);
  if (!it) return;
  const at = new Date(Number(row.dataset.hour));
  at.setMinutes(new Date(it.nextUtc).getMinutes()); // same minute, the hour dropped on
  if (at < new Date()) at.setTime(Date.now() + 60000);
  scheduleMove(name, at.toISOString());
});
$("#companies-panel").addEventListener("click", async (e) => {
  const c = e.target.closest(".sch-chip");
  if (c) { sched.edit = c.dataset.name; $("#sch-edit").innerHTML = scheduleEditHtml(); $("#sch-edit").scrollIntoView({ block: "nearest" }); return; }
  const act = e.target.closest("[data-act]")?.dataset.act;
  if (act === "sch-close") { sched.edit = null; $("#sch-edit").innerHTML = ""; }
  if (act === "sch-move") scheduleMove(sched.edit, new Date($("#sch-at").value).toISOString());
  if (act === "sch-now") { await companyCall("api/companies/run", { name: sched.edit }, "Checking within a minute."); showSchedule(); }
  if (act === "sch-open") { const n = sched.edit; sched.edit = null; showCompany(n); }
  if (act === "sch-refresh") showSchedule();
  if (act === "sch-spread") {
    if (!confirm("Even out every company's next check from now? Checks you moved by hand move too.")) return;
    try { sched.data = await api("api/schedule/spread", {}); renderSchedule(); toast("Spread out."); } catch (err) { toast(err.message, true); }
  }
  if (act === "co-schedule") showSchedule();
});


// ---------- companies: selection, dismissing, employers ----------

async function batchEnable(on) {
  const names = [...comp.sel];
  const r = await companyCall("api/companies/enable-many", { names, enabled: on }, (x) => `${fmt(x.changed)} turned ${on ? "on" : "off"}.`);
  if (r) { comp.sel.clear(); renderCompanyList(); }
}

async function openEmployer(name) {
  closeDrawer();
  Object.assign(comp, { view: "employer", employer: { name, detail: null, ai: null } });
  if ($("#companies-panel").hidden) {
    closeProfile(); closeAutomation(); closeSettings();
    $("#companies-panel").hidden = false;
    syncScrim();
  }
  $("#co-view").innerHTML = `<p class="muted">Loading…</p>`;
  try { comp.employer.detail = await api("api/companies/employer?name=" + encodeURIComponent(name)); }
  catch (e) { $("#co-view").innerHTML = `<p><button type="button" class="link" data-act="co-back">‹ All companies</button></p><p class="callout warn">${esc(e.message)}</p>`; return; }
  if (!comp.data) loadCompanies();
  renderEmployer();
}

function renderEmployer() {
  const em = comp.employer, d = em?.detail;
  if (!d) return;
  const s = d.summary;
  const ai = em.ai;
  $("#co-view").innerHTML = `
    <p><button type="button" class="link" data-act="co-back">‹ All companies</button></p>
    <h3 style="margin:0 0 4px">${esc(s.name)} <span class="tag via">via ${esc(s.via)}</span></h3>
    <p class="muted small">Found through a job search, not set up as a company: JobScraper only sees the jobs ${esc(s.via)} finds for it.
      Add it as a company to check its own careers site; its jobs then come from there, replacing ${esc(s.via)}'s copies.</p>
    ${d.names.length > 1 ? `<p class="muted small">Listed as: ${d.names.map(esc).join(", ")}</p>` : ""}
    <div class="co-actions">
      <button type="button" class="btn sm" data-act="em-jobs">Show its jobs</button>
      <button type="button" class="btn sm" data-act="em-find-ai"${em.busy ? " disabled" : ""} title="Claude searches the web for its careers page and job board (a few cents)">Find its careers page with AI</button>
      <button type="button" class="btn sm" data-act="em-guess"${em.busy ? " disabled" : ""} title="Try its name as a Greenhouse, Lever or Ashby board (free)">Guess its job board</button>
      ${s.careersUrl ? `<button type="button" class="btn primary sm" data-act="em-diagnose">Diagnose and add</button>` : ""}
    </div>
    <section class="section"><h3>Careers page</h3>
      <div class="co-actions"><input type="url" id="em-careers" value="${esc(s.careersUrl ?? "")}" placeholder="https://…/careers" style="flex:1 1 320px">
        <button type="button" class="btn sm" data-act="em-save-careers">Save</button>
        ${s.careersUrl ? `<a href="${esc(s.careersUrl)}" target="_blank" rel="noopener" class="small">Open</a>` : ""}</div>
      ${d.notes ? `<p class="muted small">${esc(d.notes)}</p>` : ""}
    </section>
    ${em.busy ? `<p class="muted">${esc(em.busy)}</p>` : ""}
    ${ai ? `<section class="section"><h3>${ai.guess ? "Job boards tried" : "What Claude found"}</h3>${foundHtml({ ...ai, ai: !ai.guess, candidates: ai.candidates })}</section>` : ""}
    <section class="section"><h3>Its jobs (${fmt(s.open)} still posted, ${fmt(s.jobs)} in all)</h3>
      <ul class="co-steps">${d.jobs.map((j) => `<li><button type="button" class="link inline" data-act="em-job" data-key="${esc(j.key)}">${esc(j.title)}</button>
        <span class="muted small">${esc(j.location ?? "")}${j.firstSeenUtc ? ` · found ${esc(ago(j.firstSeenUtc))}` : ""}${j.status ? ` · ${esc(j.status)}` : ""}</span></li>`).join("")}</ul>
    </section>`;
}

$("#companies-panel").addEventListener("click", async (e) => {
  const t = e.target.closest("[data-act]");
  const act = t?.dataset.act;
  const emRow = e.target.closest("tr[data-employer]");
  if (!act && emRow) { openEmployer(emRow.dataset.employer); return; }
  if (act === "co-sel") {
    const name = e.target.closest("tr.co-row").dataset.name;
    if (t.checked) comp.sel.add(name); else comp.sel.delete(name);
    renderCompanyList();
  }
  if (act === "co-sel-all") {
    const shown = [...document.querySelectorAll("#co-view tr.co-row[data-name]")].map((r) => r.dataset.name);
    if (t.checked) shown.forEach((n) => comp.sel.add(n)); else shown.forEach((n) => comp.sel.delete(n));
    renderCompanyList();
  }
  if (act === "co-sel-clear") { comp.sel.clear(); renderCompanyList(); }
  if (act === "co-batch-on") batchEnable(true);
  if (act === "co-batch-off") batchEnable(false);
  if (act === "co-batch-dismiss") {
    const r = await companyCall("api/companies/dismiss", { names: [...comp.sel] }, (x) => `${fmt(x.dismissed)} dismissed.`);
    if (r) renderCompanyList();
  }
  if (act === "co-dismiss-all") {
    if (!confirm("Dismiss every failing company's error? They're taken off the red dot until they work again (and come back if they fail after that).")) return;
    await companyCall("api/companies/dismiss", {}, (x) => `${fmt(x.dismissed)} dismissed.`);
  }
  if (act === "co-dismiss" && comp.name) {
    await companyCall("api/companies/dismiss", { names: [comp.name] }, "Dismissed until it works again.");
    renderCompanyDetail();
  }
  if (act === "co-all-employers") { comp.allEmployers = true; renderCompanyList(); }
  const em = comp.employer;
  if (!em) return;
  if (act === "em-jobs") {
    Object.assign(state, { f: { ...DEFAULT_FILTER, matches: [], company: `"${em.detail.summary.name}"`, source: "search" }, viewId: null });
    closeCompanies();
    reload();
  }
  if (act === "em-job") { closeCompanies(); openDrawer(t.dataset.key); }
  if (act === "em-save-careers") {
    try {
      await api("api/companies/employer/careers", { name: em.detail.summary.name, careersUrl: $("#em-careers").value });
      toast("Saved.");
      openEmployer(em.detail.summary.name);
    } catch (err) { toast(err.message, true); }
  }
  if (act === "em-find-ai" || act === "em-guess") {
    em.busy = act === "em-find-ai" ? "Claude is searching the web for its careers page, then each job board found is tried… (up to a couple of minutes)"
      : "Trying its name as a job board…";
    renderEmployer();
    try {
      em.ai = act === "em-find-ai"
        ? await api("api/companies/employer/find-ai", { name: em.detail.summary.name })
        : { ...(await api("api/companies/find", { company: em.detail.summary.name })), guess: true };
      if (act === "em-find-ai" && em.ai.careersUrl) em.detail.summary.careersUrl = em.ai.careersUrl;
      comp.found = em.ai; // its Add buttons use it
    } catch (err) { toast(err.message, true); }
    em.busy = null;
    if (comp.view === "employer") renderEmployer();
  }
  if (act === "em-diagnose") {
    comp.addName = em.detail.summary.name;
    comp.addUrl = em.detail.summary.careersUrl;
    comp.employer = null;
    showAddCompany();
    diagnose(true);
  }
});

// ---------- keyboard ----------

document.addEventListener("keydown", (e) => {
  if (e.key === "Escape") {
    if (!multi.querySelector(".multi-menu").hidden) multi.querySelector(".multi-menu").hidden = true;
    else if (!$("#modal").hidden) closeModal();
    else if (!$("#drawer").hidden && $("#drawer").classList.contains("over")) closeDrawer();
    else if (!$("#profile").hidden) closeProfile();
    else if (!$("#automation").hidden) closeAutomation();
    else if (!$("#settings").hidden) closeSettings();
    else if (!$("#companies-panel").hidden) closeCompanies();
    else if (!$("#drawer").hidden) closeDrawer();
  }
  if (e.key === "/" && !["INPUT", "SELECT", "TEXTAREA"].includes(document.activeElement?.tagName)) {
    e.preventDefault();
    $("#f-q").focus();
  }
});

// ---------- start ----------

syncFilters();
loadViews();
loadSettings();
loadSites();
loadJobs();
loadAiInfo();
markDraft();
loadScraper();
loadCompanyStatus();
loadAutomation();
pollTask();
setInterval(() => { loadStats(); loadScraper(); loadAutomation(); loadCompanyStatus(); }, 30000);
