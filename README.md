# JobScraper

A .NET 10 background service that polls career sites on a schedule and records every newly-seen job in a SQLite
database (`output/jobscraper.db`), with a web UI to filter, star, export and analyze them, and automations that send
new jobs to your phone. Sites are defined by **JSON templates**, so adding a site is usually a 1-line file, not code.

## Web UI

The UI is part of the scraper: one process does both. While JobScraper runs (`dotnet run`, or as the Windows service)
it keeps checking the career sites on schedule and also serves the page at **http://localhost:5080**. Polling doesn't
depend on the page being open, and stopping JobScraper stops both. In the page you can:

* **Sort and filter by column, like a spreadsheet.** Click a column name to sort by it; click it again to reverse the
  order, and a third time to stop sorting (the newest jobs found come first). Shift+click another column to sort by it
  next (the arrows are numbered). Each column has its own filter under its name:
  * shortlisted or not;
  * title, company and location each have "has any of" and "but none of" boxes, the same as the notification
    criteria. Separate alternatives with commas (`remote, boston` matches either); every word of one alternative must
    appear. Put a word or phrase in quotes to match it only as a whole word: "but none of" `"er"` drops "ER Nurse" but
    keeps "Manager" (this works in every text filter, the search box included);
  * when the job was posted (or "No date");
  * when the scraper found it;
  * title match (any mix of High / Medium / Low / None / Unscreened);
  * AI fit (analyzed, not analyzed, resume or context fit of 70+);
  * status: what you marked (below), or hide the jobs you're not interested in.

  The search box above the table searches every column. Filtered columns are underlined, and filters and sorting are
  remembered. Every change re-reads all the column filters, so clearing them by hand is the same as *Reset filters*, and
  the line under the table says in words what's filtering ("Filtering: title match High/Medium · posted ≤ 7 days"). The table, the export and the automations all use the same conditions, matched the same way.
* **Save views.** *Save as…* next to the search box names the table's filters and sorting (all its columns); pick a saved view from the
  list to get it back. Change a filter or the sorting while a view is picked and it shows as *(changed)*: *Save view*
  keeps the changes in that view, *Save as…* makes a new one. Views are also used in the export and by automations.
* **Export to Excel.** *Export* in the header downloads a CSV of the table as it is now (all its filters and sort, every
  matching job, not just the page), a saved view, all jobs, or conditions you set in the dialog. Choose all columns, the
  table's, or pick them. The file opens cleanly in Excel (UTF-8, and text that looks like a formula stays text), and its
  name says what's in it, e.g. `JobScraper - IT High+Medium - 2026-12-15 1430.csv`.
* **See that the scraper is working.** The *Scraper* pill in the header shows whether it is checking sites right now
  or when the next check is due. Click it for the schedule and how many checks, new jobs and failures there have been
  since it started. When the scraper records new jobs while you're looking, a "*N new jobs found · Refresh*" button
  appears instead of the table changing under you.
* **See which jobs are gone.** Jobs no longer on their site stay in the list, dimmed and struck through, with a red
  "No longer posted" badge saying when that was noticed. The selector next to the search box shows all jobs, only
  those still posted, or only those gone. Notifications are never sent for jobs that are gone.
* **Star jobs** to put them on your shortlist (the `ShortList` column).
* **Mark jobs you've dealt with:** ✓ *applied* or ✕ *not interested*, in the Status column or the job's details (click
  again to clear). Not-interested jobs are dimmed, and the Status filter can hide them.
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
* **On a phone** (in the Home Assistant app, or a narrow browser window) the jobs are shown as cards: title, company
  and location, dates, title match and fit, with the star on the left and your ✓ / ✕ marks on the right. *Sort & filter*
  opens the column sorts and filters; the header's summary and buttons scroll sideways; panels fill the screen.

The UI has no login, so it only serves this machine: it listens on localhost and refuses requests that don't come from
the page itself or that name another host. Change the address with `Ui:Url` in `appsettings.json`, or set
`"Enabled": false` to run the scraper without it.

## Automation: screening and notifications

Both are set in the web UI under *Automation* and run inside JobScraper, whether or not the page is open. They're kept in
the database.

**Screen new titles automatically.** About a minute after the scraper records new jobs, one run rates every title that
has never been screened, with Claude Haiku, as *Screen new titles* does. A burst of sites shares one run. It only does
titles never screened: after you change your resume or context it doesn't redo the rest (*Screen new titles* offers
that). Cost is about $0.03 per 1,000 titles. It's one switch for everything, and two limits keep it in check:
* a daily limit (default $0.50, under *Settings*) pauses it for the rest of the day;
* `Ai:AutoScreenMaxTitles` in `appsettings.json` (default 2,000) caps one run.

It waits while a run you started from the page is going. If its first request fails (for example, a lapsed
`ant auth login`), it waits 30 minutes before trying again, and the *Automation* panel says why.

**Automations: send notifications.** Add as many named automations as you like (*Add automation*); duplicate, delete
or turn each on and off from the list. Each one tells your phone about new jobs through Home Assistant, ntfy, Pushcut,
Pushover, IFTTT or any webhook (*Service*; *Show me how* has the steps for each), and its name is in every notification
it sends. The same job can be sent by several automations. Each automation has:
* **Which jobs:** every new job, as soon as it's found; or new jobs whose title match is, say, High or Medium. These are
  sent once the title is screened, so turn on automatic screening too, or they wait until you click *Screen new titles*.
* **Only when:** the same conditions as the table: title, company and location "has any of" and "but none of"
  (alternatives separated by commas, every word of one alternative must appear), posted within so many days (optionally
  including jobs with no date), shortlist, and AI fit minimums (such jobs are sent once they're analyzed, which isn't
  automatic). Or choose *Follow a saved view*: the automation uses the view's filters (title matches included) and
  follows it, so saving the view in the table changes the automation too (it then sends jobs found from that moment
  on). Deleting the view leaves the automation with the view's last filters as its own. A preview shows how many jobs from the last 7 days
  they would have sent, with examples.
* **Start:** only jobs found after you turn it on (or change its conditions) are sent. You can move the start earlier
  to also send jobs found before.
* **Send:** one notification per job (more than 10 at once arrive as one summary) or one summary per batch.
* **Send a test**, and its history of sent jobs.

Jobs that are no longer posted are never sent. Each automation sends a job once, recorded in the database, so a restart
doesn't repeat any. If the service can't be reached, JobScraper tries again after 1, 5, 15 and then every 60 minutes.

Each service gets the request it expects; the automation's name is the notification's title, and tapping it opens the
posting:

| Service | What to enter | What JobScraper sends |
|---|---|---|
| Home Assistant | the URL of an automation's Webhook trigger | the JSON below |
| ntfy | the topic URL, e.g. `https://ntfy.sh/your-secret-topic`; an access token for protected topics | JSON to the server root: `topic`, `title` (the automation's name), `message` (the job line, then company, location and reason), `click` |
| Pushcut (iPhone) | the webhook URL of a Pushcut notification | `title` (name), `text` (job line and details), `defaultAction.url` |
| Pushover | your user key and an application's API token | `title` (name), `message` (job line and details), `url` to the Pushover API |
| IFTTT | `https://maker.ifttt.com/trigger/EVENT/with/key/KEY` | `value1` (the automation's name), `value2` (the job line and details), `value3` (link) |
| Other webhook | any URL | the JSON below |

The job line is e.g. `High match: Senior IT Architect, Veeva Domain`, or `5 new job matches` for a summary.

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
         title: "{{ trigger.json.automation }}"
         message: "{{ trigger.json.title }}\n{{ trigger.json.message }}"
         data:
           url: "{{ trigger.json.url }}"           # iOS: tapping opens the posting
           clickAction: "{{ trigger.json.url }}"   # Android
   ```

Home Assistant answers every webhook call with OK, even when no automation uses that ID. So after *Send a test*, check
the automation's trace or your phone. One Home Assistant automation can serve all your JobScraper automations, since
each notification carries its automation's name. (A Home Assistant automation written for earlier versions, with
`title: "{{ trigger.json.title }}"`, keeps working: `title`, `message` and `url` are unchanged.)

The JSON that Home Assistant and other webhooks receive:

| Field | |
|---|---|
| `event` | `new_job`, `new_jobs` (a summary) or `test` |
| `automation`, `automationId` | the automation's name and id |
| `title` | the job line, e.g. `High match: Senior IT Architect, Veeva Domain`, or `5 new job matches` |
| `message` | company and location, plus the title-match reason; for a summary, the jobs in brief |
| `url` | the posting (for a summary, the best match's) |
| `count` | how many jobs |
| `job`, `jobs` | the best match and all of them: `title`, `company`, `location`, `url`, `titleMatch`, `titleReason`, `site`, `daysSincePosted`, `firstSeenUtc` |

## The database and the CSV

Everything lives in one SQLite file, `src/JobScraper/output/jobscraper.db` (`Scraper:Database`): every job, your stars,
the AI results, the automations and what they sent, saved views, and when each site is next due (so a restart doesn't
poll every site at once). The web UI and the command-line tools can use it at the same time.

A job's columns: `FirstSeenUtc, Site, JobId, Title, Company, Location, Department, Url, DaysSincePosted, RemovedUtc`,
then `ShortList` and the AI columns filled by the AI runs (see [AI](#ai-screen-titles-and-analyze-your-short-list)).

`DaysSincePosted` is the job's age when the scraper recorded it (as of `FirstSeenUtc`), so `FirstSeenUtc - DaysSincePosted`
is the posting date. `30+` means the site only said "30+ days ago" (rows recorded before exact-date lookups existed).
Empty means the site publishes no posting date (e.g. Novo Nordisk).

`RemovedUtc` is when the scraper noticed the job was gone from its site; blank while it's still posted. Removed jobs
stay in the list, and if one comes back the mark is cleared. To avoid false alarms, a job is marked only after it's
missing from two complete scrapes of its site in a row. Nothing is marked from a scrape that failed, found nothing, or
stopped at the template's page limit. If more than half of a site's jobs vanish at once (usually a site or template
problem), that has to be seen three times first. Jobs are compared with everything the site lists, before the template's
`filters`, so changing a filter doesn't mark jobs removed.

**`output/jobs.csv` is an export.** Every 10 minutes, when jobs or AI results changed, JobScraper rewrites it with every
job and all columns (turn that off in the *Export* dialog). If Excel has the file open, it tries again 10 minutes later.
**Changes you make to the CSV in Excel are not read back**: star jobs in the web UI instead. Use *Export* (or the
`export` command below) for any other set of jobs or columns.

**Upgrading from the CSV version.** On the first start with the database, JobScraper imports `output/jobs.csv` (columns
you had added by hand in Excel are kept and exported with the rest), the AI results in `output/ai/*.jsonl`, the
notification settings in `output/settings.json` (they become the automation "Home Assistant") and the list of jobs
already sent (`output/notifications.jsonl`), so nothing is sent again. Those files are only read: once you're happy with
the database you can delete `settings.json`, `notifications.jsonl`, `ai/*.jsonl` and `jobs.csv.lock`.

**Backups:** copy `jobscraper.db` while JobScraper is stopped (or keep the `jobs.csv` export). While it runs, the
database also has `jobscraper.db-wal` and `-shm` files next to it; they belong to it.

**Export from the command line:**

```powershell
dotnet run --project src/JobScraper --no-build -- export --view "IT High+Medium"
```

`--all` instead of `--view` exports every job; `--columns table` gives the table's columns instead of all; `--out
file.csv` chooses the file (by default `output/exports/`, named after the view).

## The Companies screen

The *Companies* button in the header has a dot for all companies at once: red when any company that's turned on is
failing (or a site file can't be read), yellow when one found no jobs on its last run, green when all are OK (grey
before any has run). Its tooltip names them. *Companies* (or the *companies* count) lists every company JobScraper checks, with a summary on top: how
many companies (on and off), jobs found and still posted, new in 24 hours and 7 days, High matches, applied, how many
are failing or found no jobs on their last run, and the job platforms in use (select one to list only its companies).
Site files that can't be read are listed there too.

* **The list:** each company's platform, status (OK, failing, settings problem, paused, no jobs posted, off, not run
  yet), jobs still posted, new in 7 days, High matches, all jobs, when it was last checked and when it's next due. Find
  a company by name, show only those with problems, with no jobs posted, turned off or added here, and sort by name,
  problems, jobs or new jobs. *No jobs posted* (the last check found none) has its own status and isn't counted as a
  problem: the Companies button's dot is red only for failing companies and yellow only for paused ones. Companies
  that are off never count. *Dismiss* (on the failing card, a company's page, or for the ticked companies) takes a
  failure off the red dot until that company works again; if it fails after that, it counts again. Tick companies
  (or all shown) to turn them on or off together.
* **A company:** its jobs, its last run (jobs listed, new, how long it took, the last error), and its settings as in a
  site file (JSON) to change and save. *Try these settings* reads the site once and shows what it finds, saving
  nothing. *Check now* runs it within a minute; *Show its jobs* filters the table to it; the switch turns it off;
  *Delete company* stops checking it (its jobs stay in the list). A job's company name, in the job's details, opens its
  company's page. Each company shows a link to its careers site: the page it was added from, else its platform's job
  board (`careersUrl` in its settings).
* **The run log** (on a company's page): every check, newest first, with when it ran, how many jobs it found (and listed
  before the site's filters), how many were new, how long it took, or the error. Select a successful run for the new
  jobs it found (select one to open it); select a failed run for the error and *What it tried*: each request and the
  site's answer, retries and waits, Cloudflare bot checks and curl, pages read, and where it stopped. The last 60 runs
  of each company are kept; the step-by-step log is kept for every failed run and the last 10 successful ones.
* **Add a company:** paste the URL of its careers page (or job board) and select *Diagnose and add*. It looks into the
  page the way a person would and reports each step:
  * reads the page (and follows a script that only sends you elsewhere), notes what it's built with (WordPress,
    HubSpot…) and what matters: jobs shown only after cookies are accepted, "no openings right now", job data written
    into the page's code;
  * finds the job boards the page embeds (an iframe), links to ("View open positions") or names in its code, or the
    platform it's built on, and if there's none, looks at the site's other job pages;
  * tries each one (a read that saves nothing) and checks whether it's already set up;
  * if no known platform works and the box is ticked, has Claude write settings from the page (one request, usually a
    few cents; tried the same way, and corrected once if they don't work). That's how a page like Isto Biologics',
    whose jobs are written into its script, can be read;
  * adds the company when the answer is clear: a board found on the company's own page (or the URL given), working,
    with jobs, and not set up already. Otherwise it shows what it found to choose from (or *Adjust by hand*). The name
    is taken from the page (its title, site name or logo) unless you enter one. *Just diagnose* does the same without
    adding.

  Without a careers page:
  * *Guess from the name* (free) recognizes job-board URLs (Greenhouse, Lever, Ashby, Workday, SmartRecruiters,
    Workable, BambooHR, Jobvite, Rippling, Paylocity, UKG, Oracle, Teamtailor, iCIMS), reads a careers page for links
    to one (and for Phenom, Eightfold, SuccessFactors, Radancy, Teamtailor and iCIMS sites on the company's own domain;
    an iCIMS portal that sends you on to the company's site is followed), or tries the name as a Greenhouse, Lever or Ashby board.
  * *Find with AI* has Claude search the web for the company's careers page and job board (one request with web
    search and web fetch, usually a few cents; the cost is shown).
  * *Set it up by hand*: pick the platform and fill in what it needs, or write the settings.

  Whatever is found is tried before you can add it, with the number of jobs and some of their titles, so you can check
  it's the right company (a guessed board name can belong to another company). A new company is checked right away.

Companies added or changed here are kept in the database (so they survive updates of the Home Assistant app); the site
files aren't changed. A company from a file that was changed here can go back to the file's settings. Deleting a
company added here removes it; deleting one from a site file (built in, or your sites folder) marks it deleted here,
since the file isn't changed, and it's listed under *Deleted companies* at the end of the list, where *Restore* brings
it back with the file's settings. Either way its jobs stay in the list. A company's name can't change, since its jobs
are recorded under it.

## Adzuna: jobs from many job boards

Adzuna gathers job listings from many job boards and offers a free API for personal job searching. In **Settings ›
Adzuna job search**, enter the app ID and key of an app created at developer.adzuna.com (or set them in the Home
Assistant app's options, *Adzuna app ID* and *Adzuna app key*, or the `ADZUNA_APP_ID` and `ADZUNA_APP_KEY` environment
variables; ones saved in Settings win). *Check* tries them with one request. Then add up to 10 searches (keywords, words
to leave out, a place and a distance) with a country and how recent the jobs must be, and *Save searches*.

The searches are kept as one company, **Adzuna** (preset `adzuna`, one partition per search), so a job several searches
find is one job, and it has a page on the Companies screen like any company. The key is added to each request only
when it's sent: it's never in the company's settings, the run log or error messages, and the page only ever shows the
app ID and the key's last 4 characters.

**No duplicates.** Adzuna mostly lists copies of jobs companies post on their own sites:
* A job Adzuna finds that's already in the list from any site, or that Adzuna lists twice under different ids, isn't
  added. Two jobs are the same when the company (ignoring punctuation, "&"/"and" and suffixes like "Inc."), the title
  and the city match; when either has no city, only if the company lists that title once.
* When a company site later lists a job Adzuna found first, the company's copy replaces Adzuna's. Your marks,
  shortlist and analysis move to it, and automations that already sent Adzuna's copy don't send it again.
* Adzuna's jobs aren't marked "no longer posted" when they leave a search (searches show recent jobs only).

**Where a job came from.** Jobs found through Adzuna show the employer as their company, with a *via Adzuna* badge;
the *Source* filter shows only jobs from company sites or only those from job searches, and the company filter still
matches the employer exactly. Employers whose jobs came only through Adzuna are listed on the Companies screen
(*Employers found through job searches*), each with a page of its own: its jobs, its careers page (enter it, or have
Claude find it with *Find its careers page with AI*, a few cents, which also tries the job boards it finds), and from
there *Diagnose and add* sets it up as a company; its own site's jobs then replace Adzuna's copies.

Each search reads up to 50 of its newest jobs per check, twice a day, and up to 250 every 3 days.

## Adding a site

You can add most companies on the Companies screen. Site files are for adding many at once, sharing them, or platforms
that need a full template.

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
| iCIMS portal | `careers-acme.icims.com/jobs/search` (also `uscareers-`, `jobs-` and other prefixes) | `{ "name": "Acme", "preset": "icims", "vars": { "host": "careers-acme.icims.com" } }` |
| iCIMS career site | `careers.acme.com/jobs` with `jibe` in the page source (the `careers-acme.icims.com` portal sends you there) | `{ "name": "Acme", "preset": "icims-site", "vars": { "host": "careers.acme.com" } }` (reads its `/api/jobs`) |
| Teamtailor | `acme.teamtailor.com/jobs`, `acme.na.teamtailor.com/jobs`, or the company's domain with `teamtailor-cdn.com` in the page source | `{ "name": "Acme", "preset": "teamtailor", "vars": { "host": "acme.na.teamtailor.com" } }` (reads its `/jobs.rss` feed) |
| Workable | `apply.workable.com/acme` | `{ "name": "Acme", "preset": "workable", "vars": { "account": "acme" } }` |
| BambooHR | `acme.bamboohr.com/careers` | `{ "name": "Acme", "preset": "bamboohr", "vars": { "company": "acme" } }` |
| Rippling | `ats.rippling.com/acme-careers/jobs` | `{ "name": "Acme", "preset": "rippling", "vars": { "board": "acme-careers" } }` |
| Jobvite | `jobs.jobvite.com/acme` | `{ "name": "Acme", "preset": "jobvite", "vars": { "company": "acme" } }` |
| Paylocity | `recruiting.paylocity.com/recruiting/jobs/All/<guid>/...` | `{ "name": "Acme", "preset": "paylocity", "vars": { "guid": "<guid>" } }` |
| UKG (UltiPro) | `recruiting.ultipro.com/<tenant>/JobBoard/<guid>/` | `{ "name": "Acme", "preset": "ukg", "vars": { "tenant": "<tenant>", "board": "<guid>" } }` |
| Oracle Recruiting | `<host>.oraclecloud.com/hcmUI/CandidateExperience/en/sites/<site>` | `{ "name": "Acme", "preset": "oracle", "vars": { "host": "<host>.oraclecloud.com", "site": "<site>" } }` |

Many big-company career sites are a branded front end over one of these. Check the job links: Lilly's and Roche's Phenom
sites, for example, link to Workday postings, and the Workday preset is the simpler way in.

Add `"company": "Acme"` to fill the Company column.

Any part of a preset can be overridden in the site file (it is deep-merged over the preset), e.g.
`"intervalMinutes": 1440` (once a day), `"pagination": { "maxPages": 60 }`, or `"filters"` (see `sites/bosch.json`, `sites/nvidia.json`).

**How often sites are checked.** Every site is checked twice a day: every 12 hours (`Scraper:DefaultIntervalMinutes`,
720). No site is checked more often than `Scraper:MinIntervalMinutes` (also 720), whatever its own `intervalMinutes`
says, so a site can be checked less often (`1440`: once a day) but not more. Career sites refuse clients that ask too
often, and a new job stays posted for weeks, so twice a day finds the same jobs.

**Spreading checks by platform.** Companies on the same job platform share that platform's limits (every Workday company
is a `*.myworkdayjobs.com` site, every iCIMS portal an `icims.com` one), so they're checked as far apart as their number
allows, with no platform named anywhere: a platform with N companies on a 12-hour interval gets one every 12/N hours,
each platform shifted so platforms don't all start together. A company that comes due less than half that spacing
(at most 15 minutes) after another one on its platform started waits until they're apart, so drift, restarts and a
paused platform resuming can't line them up back to back. A new company goes where its platform has the biggest gap.
*Check now* isn't held back.

**The Schedule page** (*Schedule* on the Companies screen) shows each platform with its companies, interval, spacing
and the closest two upcoming checks, and a 24-hour timeline of every check, coloured by platform. Drag a check to
another hour, or select it to set an exact time, check it now or open its company. *Spread out* evens out every
platform's checks from now (it also happens once after updating to this version).

**Keeping requests down.** Career sites limit how many requests they accept from one address, so JobScraper sends as
few as it can:
* *Quick checks* (`pagination.quickPages`, `fullEveryHours`): routine checks of a big list read only its first pages, and
  the whole list (which is also when jobs taken down are noticed) is read every `fullEveryHours`. With
  `pagination.newestFirst` (a list sorted newest first), a quick check stops at the first page with nothing new, usually
  page 1. Workday and Oracle work this way, with a whole read every 3 days.
* A page with fewer jobs than a full page is the last one (`pagination.shortPageEnds`, automatic when the request asks
  for `${pageSize}` jobs), so no request is made just to find an empty page.
* Exact posting dates looked up job by job (`detail`) stop at 25 a check (`detail.maxPerRun`); a new company's first
  check records the rest with what its list says.
* Big lists that can't stop early (Eightfold, Phenom, Radancy, AbbVie) are read once a day.
* Platforms read through their fullest endpoint: SuccessFactors through its job feed (`/googlefeed.xml`, every job in
  one request), Oracle 200 jobs a request, Radancy 500.
* *Not changed* answers: a list read in one request (Greenhouse, Lever, Ashby, Teamtailor, SuccessFactors…) is asked
  whether it changed since the last check (its `ETag`, sent as `If-None-Match`). A "not changed" answer (HTTP 304) is
  tiny and skips the check's work; the whole list is still read at least once a day.

### 2. A new ATS: add a preset

Write a template with `{{placeholders}}` in `src/JobScraper/presets/<name>.json`. Every company on that ATS is then a one-liner.
A preset can set defaults for its own placeholders in `"vars"` (see `presets/workday.json`).

### 3. A one-off custom site: write a full template

Find the site's JSON API in the browser's DevTools Network tab (most career pages load jobs from one), and use `"type": "json"`.
If the page is server-rendered HTML, use `"type": "html"` with CSS selectors (see `sites/hn-jobs.json`). For an RSS or
other XML feed, use `"type": "xml"`: the XML is read as JSON, so `items` and fields are the same paths (`rss.channel.item`,
`link`, an attribute as `@name`; namespace prefixes are dropped, so `<tt:city>` is `city`; see `presets/teamtailor.json`).
When a page writes its jobs into a script as a JavaScript value (`var jobs = [{ title: "..." }];`), use `"type": "js"`
with a `contentRegex` that picks the value out: it's read like JSON, but keys may be unquoted, strings single-quoted
and lists may end with a comma (see `sites/life-sciences/isto-biologics.json`).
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
These print the first jobs extracted and warn about fields that came back empty. Nothing is recorded.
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
  "company": "Acme",                    // the Company column unless fields.company is mapped
  "enabled": true,
  "intervalMinutes": 1440,              // defaults to Scraper:DefaultIntervalMinutes (720); never below Scraper:MinIntervalMinutes (720)
  "type": "json",                       // "json" (APIs), "html" (CSS selectors), "xml" (RSS/XML feeds) or "js" (a script's value)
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

**When a site refuses.** Sites on one job platform share its limits (every Workday company is a `*.myworkdayjobs.com`
site), so JobScraper checks one company per platform at a time, with a pause between pages. A request refused with HTTP
429 is retried up to 3 times after the wait the site asks for (`Retry-After`), or about 4, 8 and 16 seconds; if the site
still refuses, all of that platform's companies are left alone for 15 minutes. A **bot check** (Cloudflare's "Just a
moment..." page, which Workday shows clients it takes for bots) is never retried and never worked around: JobScraper
says who it is (its user agent is JobScraper's own) and doesn't pretend to be a browser. The whole platform is paused
for 2 hours, twice as long each time the bot check answers again right after a pause (up to a day); the pause is kept
across restarts, and its companies are checked again when it ends. The Companies screen shows the pause and its
companies as *Paused* rather than failing. Such blocks come from how many requests a platform sees from one address, so
the cure is fewer: Workday companies are checked every 6 hours, routine checks read only the first 3 pages of a listing
(`pagination.quickPages`: the newest jobs) and the whole listing is read once a day (`pagination.fullEveryHours`, which
is also when jobs no longer posted are noticed). A company's run log on the Companies screen shows each request, retry,
quick check and bot check.

Field object properties: `path` (alias `selector`), `attr` (html: read an attribute such as `href`; relative links are made absolute),
`regex` (first capture group is kept), `transform` (`date`, `epochMs`, `epochS`, `absoluteUrl`, `lower`, `upper`),
`format` (`{0}` = value), `const` (a literal value).

Paging tokens `${page}`, `${offset}` and `${pageSize}` can be used in the URL or body. In a JSON body, write them quoted (`"${offset}"`) and they are sent as numbers.
Use `partitions` when a site stops paging after a fixed depth (AbbVie stops at page 25): split the listing by a filter so
each part stays shallow.

Paging stops on an empty page, a page with nothing new (so a site that ignores the page parameter isn't looped), on reaching `total`, or at `maxPages`.

`fields` needs `title` and at least one of `id` or `url`. Jobs are deduped on site + id (or url), across restarts, using the database.

## AI: screen titles and analyze your short list

The [web UI](#web-ui) has buttons for these; the same runs are available as two commands. Both use the Claude API, and
the scraper keeps running meanwhile.

1. **Give JobScraper an Anthropic API key:** under *Settings* in the header, paste a key from the Claude Console (*API
   keys*) and select *Save key*; *Check key* verifies it with a free call (it lists the models the key can use; nothing is
   billed). The page never shows the saved key again, only its last 4 characters, and it's never written to logs or
   exports. On this PC you can instead sign in once with `ant auth login` (Anthropic's CLI) or set `ANTHROPIC_API_KEY`.
   The key is taken from, in this order: the one saved in *Settings*, the Home Assistant app's option, `ANTHROPIC_API_KEY`,
   then your `ant auth login` sign-in; the panel shows which one is in use. A new key is used by the next request, without
   a restart.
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
4. **Mark your short list:** star jobs in the [web UI](#web-ui).
5. **Analyze** the short list. For each marked job the full posting is fetched and Claude fills `ResumeFit` (0-100),
   `ResumeRelevance` (e.g. "It's an IT job"), `ResumeRationale`, `ContextFit` / `ContextRelevance` / `ContextRationale`
   (when there is a context file), `Summary`, `Seniority`, `WorkMode`, `Salary`, `SalaryEstimate` (the annual pay as
   one number: the middle of a posted range, so 100,000 - 150,000 gives 125000), `KeyRequirements` and `AnalyzedUtc`.
   Pay above what your context asks for is always treated as good, never as a worse fit:
   ```powershell
   dotnet run --project src/JobScraper --no-build -- analyze
   ```

Notes:
* `--no-build` matters while the service runs: it holds the build output open, so a build would fail.
* Every result is saved in the database as it arrives, so nothing is paid for twice and a stopped run keeps what it
  finished. `--redo` asks again anyway.
* Results belong to the version of your resume and context they were made with. After you change either, the next run
  would redo everything against the new version; the web UI asks first, and `--only-new` (both commands) does only the
  jobs without results. Results stay cached per version, so going back to an earlier version reuses its results
  rather than paying again. Earlier versions are kept in `ai/history/` (`Ai:HistoryPath` in `appsettings.json`).
* Cost: `--dry-run` estimates it. Title screening uses `claude-haiku-5-5` (all ~23,000 distinct titles is about $0.50)
  and analysis uses `claude-opus-5-5` (a few cents a job). Change the models, their effort and the automatic screening
  limit under *Settings* (the defaults come from the `Ai` section of `appsettings.json`), or for one run with e.g.
  `--Ai:TitleModel=claude-opus-5-5` (roughly $13-22 for all titles).
  Your resume and context are prompt-cached, so each extra request pays mostly for its own titles or posting.
* For analysis on Opus (and Sonnet) the server-side refusal fallback is on: if a safety classifier declines a request,
  Claude retries it with its recommended fallback model. Haiku has no such fallback; a declined title batch is reported,
  and running the command again retries just those titles.
* **The job description.** *Analyze this job* reads the posting into a collapsible *Job description* section of the
  dialog, as Markdown: the posting's own words (nothing is reworded or shortened), with its headings, lists, bold and
  links kept, and without the page around it (menus, headers and footers, cookie banners, share buttons, "similar
  jobs"). *Edit* and *Preview* switch between the text and how it looks; what's in it is what gets analyzed. The
  description is kept with the job (and shown in its details), so a later analysis doesn't read the site again; *Read it
  again from the site* does.
* Career sites limit how fast they serve postings (Workday and others answer `423 Locked` or `429`). JobScraper reads
  one posting at a time per site, a little apart, and waits and retries (up to 3 times, as long as the site asks for)
  when a site refuses. If it still refuses, that job isn't sent to Claude (an analysis from the title alone would cost
  the same and say little): it's listed as failed, to run again later. Or use *Analyze this job* and paste the job
  description into the dialog; it's analyzed from that, without reading the site.
* `analyze --postings-only` shows the posting text each marked job yields, without AI calls. Templates can say where a
  site's full posting lives with a `posting` section (see the reference below).
* `--show-request` prints the request that would be sent, without sending it.

## Running

```powershell
dotnet run --project src/JobScraper
```

Settings live in `src/JobScraper/appsettings.json` under `Scraper` (folders, database and CSV paths, default interval,
concurrency, user agent). Up to 4 sites are checked at once (`Scraper:MaxConcurrency`).

To install as a Windows Service, from an elevated prompt:

```powershell
dotnet publish src/JobScraper -c Release -o C:\Services\JobScraper
```
```powershell
sc.exe create JobScraper binPath= "C:\Services\JobScraper\JobScraper.exe" start= auto
```

When it runs as a service, `sites/`, `presets/` and `output/` are relative to the install folder.

### Memory

JobScraper is tuned to stay small: the garbage collector runs without its concurrent background mode and with
`ConserveMemory` (set in `JobScraper.csproj`), the database keeps only a small cache, and when the app goes quiet after
doing something (a round of scraping, an AI run, an export, the page loading) it compacts its memory and gives it back
to the system. Idle, with the page open or closed, it uses roughly 20-30 MB of private memory; a burst such as exporting
every job briefly takes it to around 100-150 MB. `http://localhost:5080/api/scraper` shows the numbers under `memory`.
`tools/testing/memtest.py` measures each step on a scratch copy.

### Testing

`tools/testing/` has local stand-ins (a fake career site, a fake Claude API and a fake webhook receiver) and end-to-end
checks that run a scratch copy of the build against them, so tests cost nothing and never touch your data or your
services (see its README). Unit tests: `dotnet test tests/JobScraper.Tests -c Release`.

## Home Assistant app

JobScraper also runs as a Home Assistant app, with the page in Home Assistant's sidebar (ingress) and everything it keeps
in the app's `/data` folder, so it survives updates and is in Home Assistant's backups. It adds a seventh notification
service, **Home Assistant (this instance)**, which calls one of your notify actions directly, and three sensors
(new jobs today, new High matches today, last scrape). The app is in `homeassistant/jobscraper/`; its
[DOCS.md](homeassistant/jobscraper/DOCS.md) covers installing, the API key, moving your data over from the PC, your own
site templates and backups.

**Install:** [add this repository to Home Assistant](https://my.home-assistant.io/redirect/supervisor_add_addon_repository/?repository_url=https%3A%2F%2Fgithub.com%2Fjtddigital%2FJobScraper) (or add `https://github.com/jtddigital/JobScraper` under
*Settings › Apps › App store › ⋮ › Repositories*), then install **JobScraper**. Home Assistant pulls a ready-built image
(`ghcr.io/jtddigital/jobscraper-amd64` or `-aarch64`), which `.github/workflows/ha-publish.yml` builds and publishes
when the app or its source changes on `main`; raise `version` in `homeassistant/jobscraper/config.yaml` for Home
Assistant to offer the update. To run your own changes, `python tools/ha/package.py` creates `dist/ha-app/jobscraper/`
(without `image`, so it's built on the device) to copy into Home Assistant's `local_apps` folder. Run only one copy
against your data at a time: stop the PC copy before the app starts scraping.

`.github/workflows/ha-app.yml` lints `config.yaml`, builds the image for both architectures and runs it the way the
Supervisor does, behind a simulated ingress proxy and Core API (`tools/testing/ha_docker_test.sh`).

## Limits

* Sites that render their job list only in client-side JavaScript *and* have no JSON API need a headless browser,
  which isn't built in. In practice almost all of these load from a JSON endpoint you can target with `"type": "json"`.
* iCIMS career portals sit behind a "human verification" page, so there is no preset for them.
