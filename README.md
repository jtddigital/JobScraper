# JobScraper

A .NET 10 background service that polls career sites on a schedule and appends every newly-seen job to a CSV
(`output/jobs.csv`). Sites are defined by **JSON templates**, so adding a site is usually a 1-line file, not code.

## Web UI

The UI is part of the scraper: one process does both. While JobScraper runs (`dotnet run`, or as the Windows service)
it keeps checking the career sites on schedule and also serves the page at **http://localhost:5080**. Polling doesn't
depend on the page being open, and stopping JobScraper stops both. In the page you can:

* **Sort and filter by column, like a spreadsheet.** Click a column name to sort by it; click it again to reverse the
  order. Each column has its own filter under its name:
  * shortlisted or not;
  * title, company and location each have "has any of" and "but none of" boxes, the same as the notification
    criteria. Separate alternatives with commas (`remote, boston` matches either); every word of one alternative must
    appear;
  * when the job was posted (or "No date");
  * when the scraper found it;
  * title match (any mix of High / Medium / Low / None / Unscreened);
  * AI fit (analyzed, not analyzed, resume or context fit of 70+).

  The search box above the table searches every column. Filtered columns are underlined, and filters and sorting are
  remembered.
* **See that the scraper is working.** The *Scraper* pill in the header shows whether it is checking sites right now
  or when the next check is due. Click it for the schedule and how many checks, new jobs and failures there have been
  since it started. When the scraper records new jobs while you're looking, a "*N new jobs found · Refresh*" button
  appears instead of the table changing under you.
* **See which jobs are gone.** Jobs no longer on their site stay in the list, dimmed and struck through, with a red
  "No longer posted" badge saying when that was noticed. The selector next to the search box shows all jobs, only
  those still posted, or only those gone. Notifications are never sent for jobs that are gone.
* **Star jobs** to put them on your shortlist. Stars are saved straight into the `ShortList` column, so there is no need
  to edit the CSV in Excel (which mangles long job ids and formula-like titles).
* **Click a job** for its details: the posting link, the title-match reason, and the AI analysis (resume and context
  fit with rationale, summary, seniority, work mode, salary, key requirements).
* **Keep your resume and context current** under *Resume & context* in the header:
  * upload a new resume (PDF, Word .docx, Markdown or text) with the button or by dropping the file on the panel, and
    see the text Claude reads from it;
  * write and edit your context in the page (Ctrl+S saves). Unsaved edits survive closing the panel or the page.
  * every upload, edit and restore is kept as a version. The history shows when each version was saved and how, what
    changed since the version before it, and lets you download or restore any of them. A file you change outside
    JobScraper is added to the history the next time it's used. The copies are kept in `src/JobScraper/ai/history/`.
* **Screen new titles**, **Analyze shortlist** and **Analyze this job** run the AI features. You first see what would be
  sent and the estimated cost; after you confirm, a progress window shows each result (you can stop it, or let it run in
  the background). After your resume or context changes, the first two ask whether to do only the jobs that have no
  results yet or to redo everything against the new version.

* **Automate what happens when new jobs are found** under *Automation* in the header: screen new titles
  automatically, and send notifications to your phone (see [Automation](#automation-screening-and-notifications)).

The UI has no login, so it only serves this machine: it listens on localhost and refuses requests that don't come from
the page itself or that name another host. Change the address with `Ui:Url` in `appsettings.json`, or set
`"Enabled": false` to run the scraper without it. The page can read `jobs.csv` while it is open in Excel, but stars and
AI results can't be saved until Excel closes the file.

## Automation: screening and notifications

Both are set in the web UI under *Automation* and run inside JobScraper, whether or not the page is open. The settings
are kept in `src/JobScraper/output/settings.json` (git-ignored, because webhook addresses and tokens are secrets).

**Screen new titles automatically.** About a minute after the scraper records new jobs, one run rates every title that
has never been screened, with Claude Haiku, as *Screen new titles* does. A burst of sites shares one run. It only does
titles never screened: after you change your resume or context it doesn't redo the rest (*Screen new titles* offers
that). Cost is about $0.03 per 1,000 titles. Two limits keep it in check:
* `Ai:AutoScreenDailyLimitUsd` (default $0.50) pauses it for the rest of the day.
* `Ai:AutoScreenMaxTitles` (default 2,000) caps one run.

It waits while a run you started from the page is going. If its first request fails (for example, a lapsed
`ant auth login`), it waits 30 minutes before trying again, and the *Automation* panel says why.

**Send notifications.** JobScraper tells your phone about new jobs through Home Assistant, ntfy, Pushcut, Pushover,
IFTTT or any webhook (*Service* in the panel; *Show me how* has the steps for each). You choose which jobs:
* every new job, as soon as it's found; or
* new jobs whose title match is, say, High or Medium. These are sent once the title is screened, so turn on automatic
  screening too, or they wait until you click *Screen new titles*.

You can also narrow them by any column, and every condition you set must hold:
* **Title, company, location:** "has any of" and "but none of". Separate alternatives with commas (`remote, boston`
  matches either); every word of one alternative must appear.
* **Posted:** within so many days, optionally including jobs with no posting date.
* **Shortlist:** starred or not.
* **AI fit:** a minimum resume or context fit. Such jobs are sent once they're analyzed, which isn't automatic.

The panel previews how many jobs from the last 7 days the conditions would have sent, with examples.

Only jobs found after you turn notifications on (or change which jobs they cover) are sent. Each job is sent once,
recorded in `output/notifications.jsonl`, so a restart doesn't repeat any. If the service can't be reached, JobScraper
tries again after 1, 5, 15 and then every 60 minutes. Choose one notification per job (more than 10 at once arrive as
one summary) or one summary per batch.

Each service gets the request it expects, and tapping a notification opens the posting:

| Service | What to enter | What JobScraper sends |
|---|---|---|
| Home Assistant | the URL of an automation's Webhook trigger | the JSON below |
| ntfy | the topic URL, e.g. `https://ntfy.sh/your-secret-topic`; an access token for protected topics | JSON to the server root: `topic`, `title`, `message`, `click` |
| Pushcut (iPhone) | the webhook URL of a Pushcut notification | `title`, `text`, `defaultAction.url` |
| Pushover | your user key and an application's API token | `title`, `message`, `url` to the Pushover API |
| IFTTT | `https://maker.ifttt.com/trigger/EVENT/with/key/KEY` | `value1` (title), `value2` (message), `value3` (link) |
| Other webhook | any URL | the JSON below |

Setting up Home Assistant:
1. In Home Assistant, go to *Settings › Automations & scenes* and create an automation.
2. Add the **Webhook** trigger and select *Copy URL to clipboard*. Paste the address into *Webhook URL* in
   JobScraper's *Automation* panel, and use *Send a test*. Keep *Only accessible from the local network* on when
   JobScraper runs on your home network.
3. Add an action that sends the notification. In YAML (the panel's *Show me how* fills in your webhook ID):
   ```yaml
   alias: JobScraper new jobs
   mode: queued   # several jobs at once each get a notification
   max: 25
   triggers:
     - trigger: webhook
       webhook_id: "YOUR_WEBHOOK_ID"
       allowed_methods:
         - POST
       local_only: true
   actions:
     - action: notify.mobile_app_YOUR_PHONE
       data:
         title: "{{ trigger.json.title }}"
         message: "{{ trigger.json.message }}"
         data:
           url: "{{ trigger.json.url }}"           # iOS: tapping opens the posting
           clickAction: "{{ trigger.json.url }}"   # Android
   ```

Home Assistant answers every webhook call with OK, even when no automation uses that ID. So after *Send a test*, check
the automation's trace or your phone.

The JSON that Home Assistant and other webhooks receive:

| Field | |
|---|---|
| `event` | `new_job`, `new_jobs` (a summary) or `test` |
| `title` | e.g. `High match: Senior IT Architect, Veeva Domain`, or `5 new job matches` |
| `message` | company and location, plus the title-match reason; for a summary, the jobs in brief |
| `url` | the posting (for a summary, the best match's) |
| `count` | how many jobs |
| `job`, `jobs` | the best match and all of them: `title`, `company`, `location`, `url`, `titleMatch`, `titleReason`, `site`, `daysSincePosted`, `firstSeenUtc` |

## The CSV

`FirstSeenUtc, Site, JobId, Title, Company, Location, Department, Url, DaysSincePosted, RemovedUtc`, then `ShortList` (yours to
edit) and the AI columns filled by the AI commands (see [AI](#ai-screen-titles-and-analyze-your-short-list)).

`DaysSincePosted` is the job's age when the scraper recorded it (as of `FirstSeenUtc`), so `FirstSeenUtc - DaysSincePosted`
is the posting date. `30+` means the site only said "30+ days ago" (rows recorded before exact-date lookups existed).
Empty means the site publishes no posting date (e.g. Novo Nordisk). A CSV from an older version, with a `Posted` column,
is converted on startup, and missing columns are added; the original is kept as `jobs.before-upgrade-<time>.csv`.

`RemovedUtc` is when the scraper noticed the job was gone from its site; blank while it's still posted. Removed jobs
stay in the CSV, and if one comes back the column is cleared. To avoid false alarms, a job is marked only after it's
missing from two complete scrapes of its site in a row. Nothing is marked from a scrape that failed, found nothing, or
stopped at the template's page limit. If more than half of a site's jobs vanish at once (usually a site or template
problem), that has to be seen three times first. Jobs are compared with everything the site lists, before the template's
`filters`, so changing a filter doesn't mark jobs removed.

**The CSV is now an export.** Jobs live in the database (`output/jobscraper.db`); `output/jobs.csv` is rewritten from it
every 10 minutes when something changed (turn that off in the *Export* dialog). **Changes you make to the CSV in Excel no
longer flow back**: star jobs in the web UI instead. Columns you had added by hand before the database are kept and
exported. Use *Export* in the web UI (or `JobScraper export --view "name"`) for any other set of jobs or columns.

## Adding a site

### 1. The site uses a common ATS: use a preset (most cases)

Look at the company's careers link. If it goes to one of these, drop a file in `src/JobScraper/sites/` (subfolders are fine,
e.g. `sites/pharma/`):

| ATS | Careers URL looks like | Site file |
|---|---|---|
| Greenhouse | `boards.greenhouse.io/acme` or `?gh_jid=` | `{ "name": "Acme", "preset": "greenhouse", "vars": { "board": "acme" } }` |
| Lever | `jobs.lever.co/acme` | `{ "name": "Acme", "preset": "lever", "vars": { "company": "acme" } }` |
| Ashby | `jobs.ashbyhq.com/acme` | `{ "name": "Acme", "preset": "ashby", "vars": { "board": "acme" } }` |
| SmartRecruiters | `jobs.smartrecruiters.com/Acme` | `{ "name": "Acme", "preset": "smartrecruiters", "vars": { "company": "Acme" } }` |
| Workday | `acme.wd5.myworkdayjobs.com/AcmeCareers` | `{ "name": "Acme", "preset": "workday", "vars": { "tenant": "acme", "wd": "wd5", "site": "AcmeCareers" } }` |
| Phenom | page source has `phApp` and `"refNum":"ACMEUS"`; URLs like `careers.acme.com/us/en/...` | `{ "name": "Acme", "preset": "phenom", "vars": { "host": "careers.acme.com", "refNum": "ACMEUS", "country": "us", "lang": "en" } }` |
| Eightfold | page source mentions `eightfold.ai` and `domain=acme.com` | `{ "name": "Acme", "preset": "eightfold", "vars": { "host": "careers.acme.com", "domain": "acme.com" } }` |
| SuccessFactors | `jobs.acme.com/search/?q=` with `/job/<title>/<id>/` links | `{ "name": "Acme", "preset": "successfactors", "vars": { "host": "jobs.acme.com" } }` |
| Radancy (TalentBrew) | `jobs.acme.com/search-jobs`, links like `/job/<city>/<title>/<org>/<id>` | `{ "name": "Acme", "preset": "radancy", "vars": { "host": "jobs.acme.com" } }` |
| Workable | `apply.workable.com/acme` | `{ "name": "Acme", "preset": "workable", "vars": { "account": "acme" } }` |
| BambooHR | `acme.bamboohr.com/careers` | `{ "name": "Acme", "preset": "bamboohr", "vars": { "company": "acme" } }` |
| Rippling | `ats.rippling.com/acme-careers/jobs` | `{ "name": "Acme", "preset": "rippling", "vars": { "board": "acme-careers" } }` |
| Jobvite | `jobs.jobvite.com/acme` | `{ "name": "Acme", "preset": "jobvite", "vars": { "company": "acme" } }` |
| Paylocity | `recruiting.paylocity.com/recruiting/jobs/All/<guid>/...` | `{ "name": "Acme", "preset": "paylocity", "vars": { "guid": "<guid>" } }` |
| UKG (UltiPro) | `recruiting.ultipro.com/<tenant>/JobBoard/<guid>/` | `{ "name": "Acme", "preset": "ukg", "vars": { "tenant": "<tenant>", "board": "<guid>" } }` |
| Oracle Recruiting | `<host>.oraclecloud.com/hcmUI/CandidateExperience/en/sites/<site>` | `{ "name": "Acme", "preset": "oracle", "vars": { "host": "<host>.oraclecloud.com", "site": "<site>" } }` |

Many big-company career sites are a branded front end over one of these. Check the job links: Lilly's and Roche's Phenom
sites, for example, link to Workday postings, and the Workday preset is the simpler way in.

Add `"company": "Acme"` to fill the CSV's Company column.

Any part of a preset can be overridden in the site file (it is deep-merged over the preset), e.g.
`"intervalMinutes": 180`, `"pagination": { "maxPages": 60 }`, or `"filters"` (see `sites/bosch.json`, `sites/nvidia.json`).

### 2. A new ATS: add a preset

Write a template with `{{placeholders}}` in `src/JobScraper/presets/<name>.json`. Every company on that ATS is then a one-liner.
A preset can set defaults for its own placeholders in `"vars"` (see `presets/workday.json`).

### 3. A one-off custom site: write a full template

Find the site's JSON API in the browser's DevTools Network tab (most career pages load jobs from one), and use `"type": "json"`.
If the page is server-rendered HTML, use `"type": "html"` with CSS selectors (see `sites/hn-jobs.json`).
Examples: `sites/pharma/novo-nordisk.json` (a company's own JSON API) and `sites/pharma/abbvie.json` (HTML, split into partitions).

### Finding the platform for many companies at once

`tools/find_career_boards.py` takes `Company|domain|category` lines, crawls each careers page for any of the platforms
above, verifies the board on the platform's API, and scores how pharma-like its job titles are (see the comment at the top
of the script). Review low scores and guessed boards before turning them into site files: a careers page can link to a
partner's board, and a guessed board name can belong to an unrelated company with the same name.

### Test before you deploy

```powershell
dotnet run --project src/JobScraper -- test "Acme"
```
```powershell
dotnet run --project src/JobScraper -- test path\to\draft.json
```
These print the first jobs extracted and warn about fields that came back empty. Nothing is written to the CSV.
Pass a folder to test every site in it in parallel, one summary line per site:

```powershell
dotnet run --project src/JobScraper -- test src/JobScraper/sites/pharma
```

`-- list` shows every site that loaded. The running service re-reads `sites/` on every tick (30 s), so new or edited
sites are picked up without a restart; a broken file is logged and skipped.

## Template reference

```jsonc
{
  "name": "Acme",                       // required, unique; part of the dedupe key
  "company": "Acme",                    // CSV Company column unless fields.company is mapped
  "enabled": true,
  "intervalMinutes": 60,                // defaults to Scraper:DefaultIntervalMinutes
  "type": "json",                       // "json" (APIs) or "html" (CSS selectors)
  "request": {
    "url": "https://api.example.com/jobs?page=${page}",
    "method": "GET",                    // or POST
    "headers": { "Accept": "application/json" },
    "body": { "offset": "${offset}", "limit": "${pageSize}" },  // optional JSON body
    "partitions": ["8", "9", "10"]      // optional: run the listing once per value as ${partition}, merge results
  },
  "contentPath": "results",             // html only: the response is JSON and the HTML is at this path
  "contentRegex": "window\\.data = (\\{.*?\\});",  // optional: parse only this regex group of the response (JSON embedded in a page)
  "items": "data.jobs",                 // json: path to the array of jobs ($ = root). html: CSS selector, one element per job
  "pagination": {                       // optional; omit for single-page sites
    "pageSize": 20, "startPage": 1, "maxPages": 25, "delayMs": 500,
    "total": "meta.total",              // json: optional path to the total count
    "nextSelector": "a.next"            // html: follow a "next" link instead of ${page}/${offset}
  },
  "fields": {                           // id, title, company, location, department, url, posted
    "id": "id",                         // shorthand: a path (json) or CSS selector (html)
    "title": "title",
    "location": "offices[*].name",      // [*] fans out over arrays; values are joined with "; "
    "department": "dept.name|team",     // json: a|b = first path that has a value; "city + country" joins values with ", "
    "url": { "path": "slug", "format": "https://example.com/jobs/{0}" },
    "posted": { "path": "createdAt", "transform": "epochMs" }
  },
  "filters": { "titleInclude": ["engineer"], "titleExclude": ["intern"], "locationInclude": ["remote", "US"] },
  "detail": {                           // optional: one extra request per job, for values the listing lacks
    "url": "https://api.example.com/jobs/${id}",   // ${id} / ${url} = the job's values; default "${url}"
    "type": "json",                     // json (paths), html (CSS selectors), jsonld (paths into the page's schema.org JobPosting)
    "when": { "posted": "^$|\\+" },     // only for jobs whose values match (here: no date, or "30+ days")
    "fields": { "posted": "posting.startDate" }   // may set company, location, department, posted
  },
  "posting": {                          // optional: where the full posting text is, for AI analysis
    "url": "https://api.example.com/jobs/${id}",   // default "${url}" (the job's page)
    "type": "json",                     // auto (default: page's JobPosting markup, else its main text), json, html, jsonld
    "path": "description + requirements",          // json paths (" + " joins) or a CSS selector for html
    "contentRegex": "window\\.job = (\\{.*?\\});"   // optional: read only this regex group of the response
  }
}
```

`posted` can be any date format a site uses (ISO, "Dec 15, 2026", epoch, "Posted 3 Days Ago", ...); it is turned into
`DaysSincePosted` when the job is recorded. `detail` lookups run only for jobs about to be recorded, so each job costs one
extra request, once; the first poll of a large site makes many (Workday's "30+ days" jobs, for example), later polls few.

Field object properties: `path` (alias `selector`), `attr` (html: read an attribute such as `href`; relative links are made absolute),
`regex` (first capture group is kept), `transform` (`date`, `epochMs`, `epochS`, `absoluteUrl`, `lower`, `upper`),
`format` (`{0}` = value), `const` (a literal value).

Paging tokens `${page}`, `${offset}` and `${pageSize}` can be used in the URL or body. In a JSON body, write them quoted (`"${offset}"`) and they are sent as numbers.
Use `partitions` when a site stops paging after a fixed depth (AbbVie stops at page 25): split the listing by a filter so
each part stays shallow.

Paging stops on an empty page, a page with nothing new (so a site that ignores the page parameter isn't looped), on reaching `total`, or at `maxPages`.

`fields` needs `title` and at least one of `id` or `url`. Jobs are deduped on site + id (or url), across restarts, using the CSV itself.

## AI: screen titles and analyze your short list

The [web UI](#web-ui) has buttons for these; the same runs are available as two commands. Both use the Claude API, and
the scraper keeps running meanwhile.

1. **Sign in once:** `ant auth login` (Anthropic's CLI; a Claude Console account), or set the `ANTHROPIC_API_KEY`
   environment variable.
2. **Add your files** in the [web UI](#web-ui) under *Resume & context* (upload your resume; write your context in
   the page), or put them in `src/JobScraper/ai/` yourself. They're git-ignored and sent to Claude with each request.
   - `resume.pdf` (or `.docx`, `.md`, `.txt`)
   - optionally `context.md`, what you are looking for: start from the example outline (a button in the page, or copy
     `context.example.md`)
3. **Screen titles** to help build the short list. Fills `TitleMatch` (High / Medium / Low / None) and `TitleReason`
   from the job title alone, many titles per request:
   ```powershell
   dotnet run --project src/JobScraper --no-build -- screen-titles --dry-run
   ```
   `--dry-run` prints how many distinct titles would be sent and a rough cost; run again without it to do it.
   Narrow it with `--site "Pfizer"`, `--days 3` (jobs first seen in the last 3 days) or `--limit 500`. After you change
   your resume or context, `--only-new` screens only titles that have no TitleMatch yet instead of redoing them all.
4. **Mark your short list:** star jobs in the [web UI](#web-ui), or put anything (e.g. `x`) in the `ShortList` column
   and save and close the file.
5. **Analyze** the short list. For each marked job the full posting is fetched and Claude fills `ResumeFit` (0-100),
   `ResumeRelevance` (e.g. "It's an IT job"), `ResumeRationale`, `ContextFit` / `ContextRelevance` / `ContextRationale`
   (when there is a context file), `Summary`, `Seniority`, `WorkMode`, `Salary`, `KeyRequirements` and `AnalyzedUtc`:
   ```powershell
   dotnet run --project src/JobScraper --no-build -- analyze
   ```

Notes:
* `--no-build` matters while the service runs: it holds the build output open, so a build would fail.
* Every result is saved in `output/ai/*.jsonl` before it goes into the CSV, so nothing is paid for twice, and if the CSV
  is open in Excel the command says so; close it and run the command again (no new AI calls). `--redo` asks again anyway.
* Results belong to the version of your resume and context they were made with. After you change either, the next run
  would redo everything against the new version; the web UI asks first, and `--only-new` (both commands) does only the
  jobs without results. Results stay cached per version, so going back to an earlier version reuses its results
  rather than paying again. Earlier versions are kept in `ai/history/` (`Ai:HistoryPath` in `appsettings.json`).
* Cost: `--dry-run` estimates it. Title screening uses `claude-haiku-5-5` (all ~23,000 distinct titles is about $0.50)
  and analysis uses `claude-opus-5-5` (a few cents a job). Both are set in the `Ai` section of `appsettings.json`
  (`TitleModel`, `Model`), or for one run with e.g. `--Ai:TitleModel=claude-opus-5-5` (roughly $13-22 for all titles).
  Your resume and context are prompt-cached, so each extra request pays mostly for its own titles or posting.
* For analysis on Opus (and Sonnet) the server-side refusal fallback is on: if a safety classifier declines a request,
  Claude retries it with its recommended fallback model. Haiku has no such fallback; a declined title batch is reported,
  and running the command again retries just those titles.
* `analyze --postings-only` shows the posting text each marked job yields, without AI calls. Templates can say where a
  site's full posting lives with a `posting` section (see the reference below).
* `--show-request` prints the request that would be sent, without sending it.

## Running

```powershell
dotnet run --project src/JobScraper
```

Settings live in `src/JobScraper/appsettings.json` under `Scraper` (folders, CSV path, default interval, concurrency, user agent).

To install as a Windows Service, from an elevated prompt:

```powershell
dotnet publish src/JobScraper -c Release -o C:\Services\JobScraper
```
```powershell
sc.exe create JobScraper binPath= "C:\Services\JobScraper\JobScraper.exe" start= auto
```

When it runs as a service, `sites/`, `presets/` and `output/` are relative to the install folder.

## Limits

* Sites that render their job list only in client-side JavaScript *and* have no JSON API need a headless browser,
  which isn't built in. In practice almost all of these load from a JSON endpoint you can target with `"type": "json"`.
* iCIMS career portals sit behind a "human verification" page, so there is no preset for them.
