// JobScraper web UI. Talks to the local JSON API (see Web/WebUi.cs).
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

const DEFAULTS = {
  q: "", title: "", company: "", location: "", titleNot: "", companyNot: "", locationNot: "", star: "", posted: "", found: "", match: ["High", "Medium"], fit: "", posting: "",
  sort: "match", dir: "", pageSize: 50,
};
const FILTER_KEYS = Object.keys(DEFAULTS);
const STORE_KEY = "jobscraper.filters.v2";
const saved = (() => { try { return JSON.parse(localStorage.getItem(STORE_KEY) || "{}"); } catch { return {}; } })();
const state = {
  ...DEFAULTS, ...saved, page: 1, total: 0, items: [], selected: null, detail: null, task: null, modalView: null,
  pendingRun: null, finishedTaskId: null, baselineTotal: null, scraper: null,
};

function saveFilters() {
  localStorage.setItem(STORE_KEY, JSON.stringify(Object.fromEntries(FILTER_KEYS.map((k) => [k, state[k]]))));
}

// Natural first-click direction for each column (matches the server).
const defaultDir = (sort) => (["title", "company", "location", "posted"].includes(sort) ? "asc" : "desc");
const currentDir = () => state.dir || defaultDir(state.sort);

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
  try { s = await api("/api/stats"); } catch { return; }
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
    ...(s.removed ? [chip("no longer posted", s.removed, "removed", "Jobs taken down from their sites (kept in the list, marked)")] : []),
    chip("companies", s.companies, null),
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
  Object.assign(state, DEFAULTS, { pageSize: state.pageSize, match: [] });
  if (act === "new") state.found = "1";
  if (act === "high") state.match = ["High"];
  if (act === "short") Object.assign(state, { star: "yes", sort: "fit" });
  if (act === "analyzed") Object.assign(state, { fit: "analyzed", sort: "fit" });
  if (act === "removed") Object.assign(state, { posting: "removed", sort: "found" });
  syncFilters();
  reload();
});

$("#new-jobs").addEventListener("click", () => { loadJobs(); loadSites(); });

async function loadScraper() {
  try { state.scraper = await api("/api/scraper"); } catch { return; }
  const s = state.scraper;
  const pill = $("#scraper-status");
  pill.hidden = false;
  pill.classList.toggle("busy", s.running > 0);
  pill.textContent = s.running > 0
    ? `Scraper: checking ${fmt(s.running)} site${s.running === 1 ? "" : "s"}`
    : `Scraper: idle${s.nextDueUtc ? ", next check " + clock(s.nextDueUtc) : ""}`;
  pill.title = `${fmt(s.polls)} site checks and ${fmt(s.newJobs)} new jobs since ${clock(s.startedUtc)}. Click for details.`;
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
  try { sites = await api("/api/sites"); } catch { return; }
  $("#companies").innerHTML = sites.map((s) => `<option value="${esc(s.site)}">`).join("");
}

function matchLabel() {
  if (state.match.length === 0 || state.match.length === MATCHES.length) return "All";
  return state.match.join(", ");
}

function syncFilters() {
  $("#f-q").value = state.q;
  $("#f-posting").value = state.posting;
  $("#cf-title").value = state.title;
  $("#cf-company").value = state.company;
  $("#cf-location").value = state.location;
  $("#cf-title-x").value = state.titleNot;
  $("#cf-company-x").value = state.companyNot;
  $("#cf-location-x").value = state.locationNot;
  $("#cf-star").value = state.star;
  $("#cf-posted").value = state.posted;
  $("#cf-found").value = state.found;
  $("#cf-fit").value = state.fit;
  $("#page-size").value = String(state.pageSize);
  $$("#cf-match input[type=checkbox]").forEach((c) => (c.checked = state.match.includes(c.value)));
  $("#cf-match .multi-btn").textContent = matchLabel() + " ▾";
  for (const th of $$("thead th[data-col]")) {
    const active = th.dataset.col === state.sort;
    th.classList.toggle("sorted", active);
    th.setAttribute("aria-sort", active ? (currentDir() === "asc" ? "ascending" : "descending") : "none");
    th.querySelector(".sort i").textContent = active ? (currentDir() === "asc" ? " ▲" : " ▼") : "";
    const filtered = { star: state.star, title: (state.title + state.titleNot).trim(), company: (state.company + state.companyNot).trim(),
      location: (state.location + state.locationNot).trim(), posted: state.posted,
      found: state.found, fit: state.fit, match: state.match.length && state.match.length < MATCHES.length ? "x" : "" }[th.dataset.col];
    th.classList.toggle("filtered", Boolean(filtered));
  }
}

function reload() {
  state.page = 1;
  saveFilters();
  syncFilters();
  loadJobs();
}

// Text filters wait for a pause in typing.
// Text filters keep what's typed right away (so a reload never wipes a box you're still typing in) and reload after a pause.
let typingTimer;
function onType(id, key) {
  $(id).addEventListener("input", (e) => {
    state[key] = e.target.value;
    clearTimeout(typingTimer);
    typingTimer = setTimeout(reload, 300);
  });
}
onType("#f-q", "q");
onType("#cf-title", "title");
onType("#cf-company", "company");
onType("#cf-location", "location");
onType("#cf-title-x", "titleNot");
onType("#cf-company-x", "companyNot");
onType("#cf-location-x", "locationNot");
for (const [id, key] of [["#f-posting", "posting"], ["#cf-star", "star"], ["#cf-posted", "posted"], ["#cf-found", "found"], ["#cf-fit", "fit"]])
  $(id).addEventListener("change", (e) => { state[key] = e.target.value; reload(); });

$("thead").addEventListener("click", (e) => {
  const sortButton = e.target.closest(".sort");
  if (!sortButton) return;
  const key = sortButton.dataset.sort;
  if (state.sort === key) state.dir = currentDir() === "asc" ? "desc" : "asc";
  else Object.assign(state, { sort: key, dir: "" });
  reload();
});

// Title match: a small checklist.
const multi = $("#cf-match");
multi.querySelector(".multi-btn").addEventListener("click", () => {
  const menu = multi.querySelector(".multi-menu");
  menu.hidden = !menu.hidden;
  multi.querySelector(".multi-btn").setAttribute("aria-expanded", String(!menu.hidden));
});
multi.querySelector(".multi-menu").addEventListener("change", () => {
  state.match = $$("#cf-match input:checked").map((c) => c.value);
  reload();
});
multi.querySelector(".multi-links").addEventListener("click", (e) => {
  const set = e.target.closest("[data-set]")?.dataset.set;
  if (!set) return;
  state.match = set === "all" ? [] : ["High", "Medium"];
  reload();
});
document.addEventListener("click", (e) => {
  if (!multi.contains(e.target)) multi.querySelector(".multi-menu").hidden = true;
});

$("#page-size").addEventListener("change", (e) => { state.pageSize = Number(e.target.value); reload(); });
const resetFilters = () => { Object.assign(state, DEFAULTS, { pageSize: state.pageSize }); reload(); };
$("#f-reset").addEventListener("click", resetFilters);
$("#empty-reset").addEventListener("click", resetFilters);
$("#prev").addEventListener("click", () => { if (state.page > 1) { state.page--; loadJobs(); } });
$("#next").addEventListener("click", () => { if (state.page * state.pageSize < state.total) { state.page++; loadJobs(); } });
$("#refresh").addEventListener("click", () => { loadJobs(); loadSites(); });

// ---------- jobs table ----------

function query() {
  const p = new URLSearchParams({ sort: state.sort, dir: currentDir(), page: state.page, pageSize: state.pageSize });
  const set = (k, v) => {
    if (typeof v === "string") v = v.trim();
    if (v !== "" && v != null) p.set(k, v);
  };
  set("q", state.q);
  set("posting", state.posting);
  set("title", state.title);
  set("company", state.company);
  set("location", state.location);
  set("titleNot", state.titleNot);
  set("companyNot", state.companyNot);
  set("locationNot", state.locationNot);
  if (state.star) p.set("shortlisted", state.star === "yes" ? "true" : "false");
  if (state.posted === "unknown") p.set("postedUnknown", "true");
  else set("postedWithin", state.posted);
  set("seenWithin", state.found);
  if (state.match.length > 0 && state.match.length < MATCHES.length) p.set("match", state.match.join(","));
  ({ analyzed: () => p.set("analyzed", "true"), none: () => p.set("analyzed", "false"),
     r70: () => p.set("minResumeFit", "70"), r50: () => p.set("minResumeFit", "50"), c70: () => p.set("minContextFit", "70") })[state.fit]?.();
  return p;
}

let jobsRequest = 0;
async function loadJobs() {
  const request = ++jobsRequest;
  try {
    const data = await api("/api/jobs?" + query());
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
    const classes = [state.selected === j.key ? "selected" : "", j.removedUtc ? "removed" : ""].filter(Boolean).join(" ");
    const gone = j.removedUtc
      ? ` <span class="badge gone" title="The scraper noticed it was gone on ${esc(new Date(j.removedUtc).toLocaleString())}">No longer posted · ${esc(ago(j.removedUtc))}</span>` : "";
    return `<tr data-key="${esc(j.key)}"${classes ? ` class="${classes}"` : ""}>
      <td class="c-star"><button type="button" class="star" aria-pressed="${j.shortListed}" aria-label="Shortlist" title="${j.shortListed ? "Remove from shortlist" : "Add to shortlist"}">&#9733;</button></td>
      <td class="title-cell"><div><span class="t">${esc(j.title)}</span>${gone}</div>${reason ? `<div class="reason">${esc(reason)}</div>` : ""}</td>
      <td>${esc(j.company)}</td>
      <td class="loc muted">${esc(j.location)}</td>
      <td class="num">${postedText(j.days, j.daysAtLeast)}</td>
      <td class="num muted" title="${esc(j.firstSeenUtc)}">${esc(ago(j.firstSeenUtc))}</td>
      <td><span class="badge ${matchClass(j.titleMatch)}">${esc(j.titleMatch || "Unscreened")}</span></td>
      <td>${fitPills(j)}</td>
    </tr>`;
  }).join("");
  $("#empty").hidden = state.items.length > 0;
  const from = state.total ? (state.page - 1) * state.pageSize + 1 : 0;
  $("#count").textContent = `${fmt(from)}–${fmt(Math.min(state.page * state.pageSize, state.total))} of ${fmt(state.total)} jobs`;
  $("#prev").disabled = state.page <= 1;
  $("#next").disabled = state.page * state.pageSize >= state.total;
}

$("#rows").addEventListener("click", (e) => {
  const tr = e.target.closest("tr[data-key]");
  if (!tr) return;
  if (e.target.closest(".star")) toggleStar(tr.dataset.key);
  else openDrawer(tr.dataset.key);
});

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
    await api("/api/shortlist", { keys: [key], on });
    toast(on ? "Added to your shortlist" : "Removed from your shortlist");
    loadStats();
  } catch (e) {
    showStar(key, !on);
    toast(e.message, true);
  }
}

// ---------- job details ----------

async function openDrawer(key) {
  state.selected = key;
  for (const tr of $$("#rows tr[data-key]")) tr.classList.toggle("selected", tr.dataset.key === key);
  try {
    state.detail = await api("/api/job?key=" + encodeURIComponent(key));
  } catch (e) {
    toast("Could not load the job: " + e.message, true);
    return;
  }
  renderDrawer();
  closeProfile();
  closeAutomation();
  $("#drawer").hidden = false;
  $("#scrim").hidden = false;
  $("#drawer").focus();
}

function closeDrawer() {
  $("#drawer").hidden = true;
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
  ].filter(Boolean).map((f) => `<span class="fact">${esc(f)}</span>`).join("");
  const reqs = (d.KeyRequirements || "").split(";").map((r) => r.trim()).filter(Boolean);

  $("#drawer").innerHTML = `
    <button type="button" class="close" data-act="close" aria-label="Close">&times;</button>
    <h2>${esc(d.Title)}</h2>
    <div class="sub">${esc(d.Company || d.Site)}${d.Location ? " · " + esc(d.Location) : ""}</div>
    ${d.RemovedUtc ? `<div class="callout warn gone-note"><b>No longer posted.</b> The scraper noticed on
      ${esc(new Date(d.RemovedUtc).toLocaleString())} that ${esc(d.Site)} no longer lists this job, so the link may not work.
      It stays in your list.</div>` : ""}
    <div class="row-actions">
      ${url ? `<a class="btn primary" href="${esc(url)}" target="_blank" rel="noopener noreferrer">Open posting &#8599;</a>` : ""}
      <button type="button" class="btn" data-act="star" aria-pressed="${on}">${on ? "&#9733; On your shortlist" : "&#9734; Add to shortlist"}</button>
      <button type="button" class="btn" data-act="analyze">${analyzed ? "Re-analyze" : "Analyze this job"}</button>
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
    </div>`;
}

$("#drawer").addEventListener("click", (e) => {
  const act = e.target.closest("[data-act]")?.dataset.act;
  const d = state.detail;
  if (act === "close") closeDrawer();
  if (!d) return;
  if (act === "star") toggleStar(d.Key);
  if (act === "analyze") startAi({ kind: "analyze", keys: [d.Key], redo: Boolean(d.AnalyzedUtc) });
});
$("#scrim").addEventListener("click", () => { closeDrawer(); closeProfile(); closeAutomation(); });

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
    plan = await api("/api/ai/plan", request);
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
  openModal(`
    <h2 id="modal-title">${title}</h2>
    ${body}
    <ul class="sample" id="plan-sample">${sampleList(choice ? plan.onlyNew : plan)}</ul>
    <div class="buttons">
      <button type="button" class="btn" data-act="close">Cancel</button>
      <button type="button" class="btn primary" data-act="run">Run</button>
    </div>`);
}

async function runAi() {
  const scope = $("#modal input[name=scope]:checked")?.value;
  if (scope) state.pendingRun = { ...state.pendingRun, onlyNew: scope === "new" };
  try {
    state.task = await api("/api/ai/run", state.pendingRun);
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
    const t = await api("/api/ai/task");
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
  if (act === "stop") {
    try { await api("/api/ai/cancel", {}); toast("Stopping after the requests in flight…"); } catch (err) { toast(err.message, true); }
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
    const p = await api("/api/ai/profile");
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
const fileUrl = (kind, id) => `/api/profile/${kind}/versions/${encodeURIComponent(id)}/file`;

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
    state.profile = await api("/api/profile");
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
    const res = await fetch("/api/profile/resume?name=" + encodeURIComponent(file.name), {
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
    const r = await api("/api/profile/context", { text: sent, baseSha: ctx.sha });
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
    const r = await api("/api/profile/context/example");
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
    versionTexts.set(key, api(`/api/profile/${kind}/versions/${encodeURIComponent(id)}/text`)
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
    const r = await api(`/api/profile/${kind}/restore`, { id });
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

const auto = { data: null, formBase: null };

async function loadAutomation() {
  try {
    auto.data = await api("/api/automation");
  } catch {
    return;
  }
  renderAutomation();
}

function openAutomation() {
  closeDrawer();
  closeProfile();
  $("#automation").hidden = false;
  syncScrim();
  loadAutomation();
  $("#automation").focus();
}

function closeAutomation() {
  $("#automation").hidden = true;
  syncScrim();
}

function syncScrim() {
  $("#scrim").hidden = $("#drawer").hidden && $("#profile").hidden && $("#automation").hidden;
}

const dollars = (n) => (n == null ? "" : n < 0.01 ? "under $0.01" : `$${n.toFixed(2)}`);

function renderAutomation(resetForm = false) {
  const d = auto.data;
  if (!d) return;
  const s = d.settings, a = d.autoScreen, w = d.webhook;
  const button = $("#btn-automation");
  button.classList.toggle("on", s.autoScreen || s.webhook.enabled);
  button.classList.toggle("busy", a.running);
  button.title = [s.autoScreen ? "New titles are screened automatically" : "", s.webhook.enabled ? "Notifications about new jobs are on" : ""]
    .filter(Boolean).join(". ") || "Screen new titles automatically, send notifications about new jobs";
  $("#wh-max").textContent = d.maxSingle;

  // Automatic screening
  $("#auto-screen").checked = s.autoScreen;
  const status = $("#auto-status");
  const waiting = state.stats?.matches?.Unscreened ?? 0;
  let text, warn = false;
  if (!s.autoScreen) {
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

  // Notifications
  if (resetForm || !auto.formBase || !webhookDirty()) fillWebhookForm(s.webhook);
  $("#wh-recent").innerHTML = w.recent.length ? `<ul class="versions">${w.recent.map((r) => `
    <li class="version">
      <div class="v-main">
        <div>${r.match ? `<span class="badge ${matchClass(r.match)}">${esc(r.match)}</span> ` : ""}<b>${esc(r.title)}</b></div>
        <div class="muted">${esc(r.company)} · ${esc(ago(r.at))}${r.ok ? "" : ` · <span class="error">not sent: ${esc(r.error)}</span>`}</div>
      </div>
    </li>`).join("")}</ul>` : `<p class="muted">Nothing sent yet.</p>`;
  updateWebhookState();
}

// What each notification service needs, and how to set it up.
const SERVICES = {
  homeassistant: {
    url: "Webhook URL", placeholder: "http://homeassistant.local:8123/api/webhook/…",
    hint: "The URL of a Webhook trigger in a Home Assistant automation.",
  },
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
  $("#wh-user-field").hidden = !s.user;
  $("#wh-token-field").hidden = !s.token;
  if (s.token) $("#wh-token-label").textContent = s.token;
  $("#wh-hint").textContent = s.hint;
  if (!$("#wh-help").hidden) $("#wh-help").innerHTML = helpHtml(id);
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
        <span class="muted"><code>mode: queued</code> makes sure several jobs at once each get their own notification.</span></p>`;
    case "ntfy":
      return steps([
        "Install the ntfy app (Android or iPhone) and subscribe to a topic. Anyone who knows a topic's name on ntfy.sh can read it, so use a name that's hard to guess, " +
          `like <code>${suggestedTopic}</code> <button type="button" class="link inline" data-act="ntfy-topic">use it</button>.`,
        "Enter the topic's address above: <code>https://ntfy.sh/</code> followed by the topic name, or your own ntfy server's address.",
        "For a topic that needs a login, create an access token (in the ntfy web app under <b>Account</b>, or <code>ntfy token add</code>) and enter it.",
        "Use <b>Send a test</b>. Tapping a notification opens the posting.",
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
        "<b>Then That</b>: <b>Notifications › Send a rich notification from the IFTTT app</b>, with Title <code>{{Value1}}</code>, Message <code>{{Value2}}</code> and Link URL <code>{{Value3}}</code>.",
        "Open <b>ifttt.com/maker_webhooks</b> and select <b>Documentation</b> to see your key. Enter <code>https://maker.ifttt.com/trigger/job_found/with/key/</code> followed by the key above.",
        "Use <b>Send a test</b>. IFTTT's free plan limits how many applets you can have.",
      ]);
    default:
      return steps([
        "JobScraper POSTs JSON to the address: <code>title</code>, <code>message</code> and <code>url</code> ready for a notification, plus <code>event</code>, <code>count</code>, <code>job</code> (the best match) and <code>jobs</code> (all of them, with every column).",
        "Any 2xx answer counts as delivered; other answers are retried later.",
      ]);
  }
}

function readWebhookForm() {
  return {
    enabled: $("#wh-enabled").checked,
    service: $("#wh-service").value,
    url: $("#wh-url").value.trim(),
    token: $("#wh-token").value.trim(),
    userKey: $("#wh-user").value.trim(),
    everyNewJob: $("input[name=wh-scope]:checked")?.value === "every",
    matches: $$("#wh-matches input:checked").map((c) => c.value),
    summary: $("input[name=wh-mode]:checked")?.value === "summary",
    filter: {
      title: $("#wh-title").value.trim(), titleExclude: $("#wh-title-x").value.trim(),
      company: $("#wh-company").value.trim(), companyExclude: $("#wh-company-x").value.trim(),
      location: $("#wh-location").value.trim(), locationExclude: $("#wh-location-x").value.trim(),
      postedWithinDays: numberOrNull($("#wh-posted").value), includeUndated: $("#wh-undated").checked,
      starred: $("#wh-starred").value,
      minResumeFit: numberOrNull($("#wh-rfit").value), minContextFit: numberOrNull($("#wh-cfit").value),
    },
  };
}

function numberOrNull(v) {
  return v === "" || v == null || Number.isNaN(Number(v)) ? null : Number(v);
}

function fillWebhookForm(w) {
  $("#wh-enabled").checked = w.enabled;
  $("#wh-service").value = w.service || "homeassistant";
  $("#wh-url").value = w.service === "pushover" ? "" : w.url;
  $("#wh-token").value = w.token ?? "";
  $("#wh-user").value = w.userKey ?? "";
  applyService();
  $(`input[name=wh-scope][value=${w.everyNewJob ? "every" : "matches"}]`).checked = true;
  $$("#wh-matches input").forEach((c) => (c.checked = w.matches.includes(c.value)));
  $(`input[name=wh-mode][value=${w.summary ? "summary" : "each"}]`).checked = true;
  const f = w.filter ?? {};
  $("#wh-title").value = f.title ?? "";
  $("#wh-title-x").value = f.titleExclude ?? "";
  $("#wh-company").value = f.company ?? "";
  $("#wh-company-x").value = f.companyExclude ?? "";
  $("#wh-location").value = f.location ?? "";
  $("#wh-location-x").value = f.locationExclude ?? "";
  $("#wh-posted").value = f.postedWithinDays == null ? "" : String(f.postedWithinDays);
  $("#wh-undated").checked = f.includeUndated ?? true;
  $("#wh-starred").value = f.starred ?? "";
  $("#wh-rfit").value = f.minResumeFit ?? "";
  $("#wh-cfit").value = f.minContextFit ?? "";
  auto.formBase = JSON.stringify(readWebhookForm());
  previewWebhook();
}

// How many recent jobs the criteria in the form would have matched (whether or not anything was sent).
let previewTimer, previewSeq = 0;
function previewWebhook() {
  clearTimeout(previewTimer);
  previewTimer = setTimeout(async () => {
    const seq = ++previewSeq;
    const f = readWebhookForm();
    let p;
    try {
      p = await api("/api/automation/preview", f);
    } catch {
      return;
    }
    if (seq !== previewSeq) return;
    const box = $("#wh-preview");
    if (!f.everyNewJob && f.matches.length === 0) {
      box.textContent = "Pick at least one title match, or choose every new job.";
      return;
    }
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
  if (!d) return;
  const f = readWebhookForm(), s = d.settings.webhook, w = d.webhook;
  const dirty = webhookDirty();
  $("#wh-save").disabled = !dirty;
  $("#wh-matches").classList.toggle("disabled", f.everyNewJob);
  $$("#wh-matches input").forEach((c) => (c.disabled = f.everyNewJob));

  const st = $("#wh-state");
  st.classList.toggle("dirty", dirty);
  if (dirty) st.textContent = "Unsaved changes";
  else if (!s.enabled) st.textContent = "Off.";
  else if (w.failing) st.textContent = `Not working: ${w.lastError} Trying again ${w.retryAfterUtc ? "at " + clock(w.retryAfterUtc) : "soon"}.`;
  else st.textContent = `On: jobs found since ${clock(s.sinceUtc)} are sent.${w.lastSentUtc ? ` Last sent ${ago(w.lastSentUtc)}.` : ""}`;
  st.classList.toggle("error", !dirty && s.enabled && w.failing);

  // Title matches come from screening: without automatic screening they wait for a manual run.
  const note = $("#wh-note");
  const needsScreening = f.enabled && !f.everyNewJob && !d.settings.autoScreen;
  const needsAnalysis = f.enabled && (f.filter.minResumeFit != null || f.filter.minContextFit != null);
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
      title: "{{ trigger.json.title }}"
      message: "{{ trigger.json.message }}"
      data:
        url: "{{ trigger.json.url }}"
        clickAction: "{{ trigger.json.url }}"`;
}

async function saveAutomation(settings, successMessage, resetForm = true) {
  try {
    auto.data = await api("/api/automation", settings);
    renderAutomation(resetForm);
    if (successMessage) toast(successMessage);
    return true;
  } catch (e) {
    toast(e.message, true);
    return false;
  }
}

$("#btn-automation").addEventListener("click", openAutomation);

$("#auto-screen").addEventListener("change", async (e) => {
  const on = e.target.checked;
  const saved = auto.data?.settings;
  if (!saved) return;
  const ok = await saveAutomation({ ...saved, autoScreen: on },
    on ? "Automatic screening is on: new titles are screened about a minute after they're found." : "Automatic screening is off.", false);
  if (!ok) e.target.checked = !on;
});

$("#wh-form").addEventListener("input", () => { updateWebhookState(); previewWebhook(); });
$("#wh-form").addEventListener("change", (e) => {
  if (e.target.id === "wh-service") {
    applyService();
    $("#wh-result").hidden = true;
  }
  updateWebhookState();
  previewWebhook();
});
$("#wh-form").addEventListener("submit", async (e) => {
  e.preventDefault();
  const f = readWebhookForm();
  $("#wh-result").hidden = true;
  await saveAutomation({ ...auto.data.settings, webhook: f },
    f.enabled ? "Saved. Notifications cover jobs found from now on." : "Saved. Notifications are off.");
});

$("#wh-test").addEventListener("click", async () => {
  const button = $("#wh-test"), result = $("#wh-result");
  button.disabled = true;
  button.textContent = "Sending…";
  try {
    const r = await api("/api/automation/test", readWebhookForm());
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

// ---------- keyboard ----------

document.addEventListener("keydown", (e) => {
  if (e.key === "Escape") {
    if (!multi.querySelector(".multi-menu").hidden) multi.querySelector(".multi-menu").hidden = true;
    else if (!$("#modal").hidden) closeModal();
    else if (!$("#profile").hidden) closeProfile();
    else if (!$("#automation").hidden) closeAutomation();
    else if (!$("#drawer").hidden) closeDrawer();
  }
  if (e.key === "/" && !["INPUT", "SELECT", "TEXTAREA"].includes(document.activeElement?.tagName)) {
    e.preventDefault();
    $("#f-q").focus();
  }
});

// ---------- start ----------

syncFilters();
loadSites();
loadJobs();
loadAiInfo();
markDraft();
loadScraper();
loadAutomation();
pollTask();
setInterval(() => { loadStats(); loadScraper(); loadAutomation(); }, 30000);
