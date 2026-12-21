# Changelog

## 1.0.23

- Dismiss company errors from the red dot (all at once, one company, or the ticked ones); a dismissed company counts
  again only if it fails after working. Companies that are off never count toward the dot or the summary.
- Turn many companies on or off at once: tick them (or all shown) in the Companies list.
- Jobs found through Adzuna show their employer with a *via Adzuna* badge, and a *Source* filter separates company
  sites from job searches; the company filter matches the employer exactly.
- Employers found through Adzuna have pages of their own (Companies › *Employers found through job searches*): their
  jobs, their careers page, *Find its careers page with AI*, and *Diagnose and add* to set them up as companies.
- Company pages link to the company's careers site.

## 1.0.22

- Checks are spread by job platform: companies on the same platform (Workday, iCIMS, Greenhouse…) are checked as far
  apart as their number allows (Workday's 71: about 10 minutes apart; Greenhouse's 107: about 7), and one that comes
  due right after another on its platform waits. Worked out from the companies themselves, nothing hardcoded. Everything
  is spread out once after this update.
- A **Schedule** page (on the Companies screen): each platform's spacing and closest upcoming checks, and a 24-hour
  timeline of checks to drag to another hour, set to an exact time, or check now. *Spread out* evens everything out.
- The Companies screen loads faster (the site files are read at most every 10 seconds).

## 1.0.21

- Fixed "Adzuna couldn't be reached: The character set provided in ContentType is invalid": Adzuna labels its answers
  with a character set .NET doesn't accept. Answers are now read whatever their label says (any site, not just Adzuna).

## 1.0.20

- **Adzuna job search**: jobs gathered from many job boards. Enter an Adzuna app ID and key in Settings (or the app's
  options: *Adzuna app ID*, *Adzuna app key*) and add up to 10 searches. The key is never shown, logged or put in
  settings (only its last 4 characters are shown).
- No duplicates: a job Adzuna finds that's already in your list (or that it lists twice) isn't added, and when a
  company's own site later lists a job Adzuna found first, the company's copy replaces it, keeping your marks,
  analysis and what was already notified.

## 1.0.19

- SuccessFactors companies are read through their job feed: every job in one request (Boehringer Ingelheim: 1 request
  instead of about 36), and the whole list every check, so jobs taken down are noticed sooner. The feed also lists
  jobs posted in other languages, which the site's English search page left out.
- Oracle reads 200 jobs a request (was 25); Radancy 500 (was 100).
- Lists read in one request (Greenhouse, Lever, Ashby, Teamtailor, SuccessFactors…) ask the site whether anything
  changed since the last check. A "not changed" answer is tiny (Ashby's full answer is about 14 MB, Lever's 6 MB) and
  skips the check's work; the whole list is still read at least once a day.

## 1.0.18

- About half the requests to career sites, so they refuse JobScraper less often:
  - Workday, SuccessFactors and Oracle: routine checks read only the newest jobs and stop at the first page with
    nothing new (usually one request); the whole list is read every 3 days (Workday: was daily).
  - No more extra request just to find the end of a list.
  - Exact posting dates are looked up for at most 25 new jobs a check (a new company's first check used to make one
    request per job, sometimes hundreds).
  - Big lists that can't stop early (Eightfold, Phenom, Radancy, AbbVie) are read once a day instead of twice.
- Jobs taken down from a Workday, SuccessFactors or Oracle site are noticed within 3 days (at the whole read).

## 1.0.17

- *Diagnose and add* on the Companies screen: paste a careers page's address and JobScraper looks into it step by step
  (what it's built with, the job board it embeds or links to, where a script sends it, jobs shown only after cookies,
  "no openings", job data written into the page), tries what it finds, says if it's already set up, and adds the
  company when the answer is clear. When no known job platform works, Claude can write settings from the page (a few
  cents), tried the same way. *Just diagnose* does it without adding. The company's name is taken from the page.

## 1.0.16

- Added Elevar Therapeutics (its careers page embeds a Paylocity job board).

## 1.0.15

- In a job's details, the company name opens that company's page on the Companies screen.
- *Delete company* on any company's page, built-in ones included. It's no longer checked and its jobs stay in the
  list; a built-in company is listed under *Deleted companies*, where it can be restored.
- *No jobs posted* is its own status (an outlined grey dot) and no longer counts as a problem: the Companies button's
  dot is red for failing companies and yellow for paused ones only. There's a filter for it in the list.

## 1.0.14

- Every company, on every platform, is checked twice a day (every 12 hours) instead of every hour or every few hours.
  No site is checked more often than that, whatever its own settings say, including companies added on the Companies
  screen (`intervalMinutes` can still make a site less frequent, such as `1440` for once a day).
- Workday: of its two checks a day, one reads the whole list and one only the newest pages.

## 1.0.13

- Workday kept refusing with Cloudflare's bot check because of how many requests JobScraper sent it (all 71 Workday
  companies' whole listings, mostly every hour). Now:
  - A bot check is never retried. Every Workday company is left alone for 2 hours, twice as long each time it happens
    again right after a pause (up to a day), also across restarts; they're checked again when the pause ends.
  - Workday companies are checked every 6 hours; routine checks read only the first 3 pages (the newest jobs), and the
    whole list is read once a day. That's about a tenth of the requests.
  - The Companies screen shows the pause, and its companies as *Paused* (yellow) instead of failing.
- JobScraper no longer tries to get past bot checks: it sends its own user agent again instead of a browser's, and
  the curl fallback is gone (curl is no longer in the app).

## 1.0.12

- New job platform: iCIMS, both its career portals (`careers-<company>.icims.com`) and the newer career sites on a
  company's own domain (read through their job API). The Companies screen's finder recognizes both, and follows a
  portal that sends you on to the company's site.
- Added 19 companies on iCIMS: Rocket Pharmaceuticals, Monte Rosa Therapeutics, Karyopharm Therapeutics, Shionogi,
  Incyte, Pacira BioSciences, Celldex Therapeutics; Alcami, WuXi AppTec, Lumanity, Cambrex, Medpace (pharma services);
  Werfen, LeMaitre Vascular, Bio-Rad, Waters, Bruker, Meridian Bioscience, Endologix (life sciences: diagnostics,
  devices, lab instruments).
- Added Isto Biologics, whose careers page lists jobs in a script (no job platform). It lists none right now.
- Site templates can read jobs written into a page's script as JavaScript (`"type": "js"`).
- The Companies screen's finder now uses JobScraper's own user agent, like the scraper.

## 1.0.11

- The Companies button shows a status dot for all companies: red if any is failing, yellow if any found no jobs,
  green when all are OK. Hover over it for which ones. Companies turned off don't count.

## 1.0.10

- A **run log** on each company's page: every check with what it found and how many were new, or its error. Select
  a run for the new jobs it found, or, for a failed run, what it tried: each request and answer, retries and waits,
  bot checks, pages read and the error.
- Unsaved changes to a company's settings are no longer lost when the Companies screen refreshes.

## 1.0.9

- Works on a phone: on an iPhone (or any narrow screen) jobs are cards, *Sort & filter* opens the column sorts and
  filters, the header scrolls sideways, and panels and dialogs fill the screen. Fields no longer make iOS zoom in.
- Workday sites refusing with HTTP 429: companies on one platform are checked one at a time, a second apart per page;
  refusals are retried with growing, randomized waits and then the platform is left alone for a few minutes; requests
  look like a browser's. When Cloudflare's bot check refuses the app's own HTTP client, the request is retried with curl
  (now in the app), and that platform keeps using curl for 6 hours if it works.

## 1.0.8

- New job platform: Teamtailor (`<company>.teamtailor.com`, `<company>.na.teamtailor.com`, or a company's own domain
  running on Teamtailor). It reads the site's RSS feed, which lists every job with its location, department and
  posting date. The Companies screen's finder recognizes Teamtailor URLs and pages.
- Added RoslinCT US (Teamtailor).
- Site templates can read XML feeds (`"type": "xml"`), with the same paths as JSON.

## 1.0.7

- New **Companies** screen: every company checked, with a summary (jobs, new jobs, High matches, problems, platforms),
  each company's status, jobs, last run and errors, and its settings to change, try and save. Check a company now,
  turn it off, or show its jobs.
- Add a company: from a job board or careers page URL, by trying the name on common job boards, with AI (Claude
  searches the web for the job board), or by hand. Every board found is tried before it's added.
- Unreadable site files and site settings problems are shown instead of only logged.

## 1.0.6

- Saved views: with a view picked, changing a filter or the sorting marks it "(changed)", and *Save view* updates that
  view. *Save as…* saves a new one.
- Automations can follow a saved view: they use the view's filters, and saving the view in the table changes them too.
- Saving an automation without changing its conditions (renaming it, say) no longer restarts it from that moment.

## 1.0.5

- Analyze this job reads the job description into the dialog, as Markdown: the posting's own words, with its headings,
  lists, bold and links, and without the page around it (menus, cookie banners, "similar jobs"). It's in a collapsible
  section where you can edit it or preview it; what's there is what gets analyzed.
- The description is kept with the job, so analyzing it again doesn't read the site again ("Read it again from the site"
  does). The job's details show it too.

## 1.0.4

- The table's filter is rebuilt from the visible column filters on every change, so clearing them by hand is the same as
  Reset filters: nothing set earlier (a saved view, a header shortcut) can keep filtering unseen.
- Under the table, "Filtering: …" says in words what the filter keeps.
- With a star or Status filter on, starring or marking a job refreshes the list right away.

## 1.0.3

- Analyze this job: paste the job description into the dialog to analyze from it instead of reading the site.
- Postings are read one at a time per site, spaced out, and a site that answers 423 or 429 (limiting requests) is retried
  after the wait it asks for. A job whose site still refuses isn't sent to Claude; it's listed as failed, to run again.
- The page's files are checked on every load, so an update never shows a stale page.

## 1.0.2

- Mark jobs ✓ applied or ✕ not interested (Status column, job details); filter and sort by it.
- Sort by several columns (Shift+click), stop sorting with a third click; saved views keep all their sorting.
- A word in quotes in any text filter matches only the whole word: "but none of" `"er"` keeps "Manager".
- Job analysis fills an estimated annual salary (the middle of the posted range); jobs analyzed before get it from
  their salary text. Pay above your target never lowers the fit.
- "Sent by this automation": click a job to open it; the list scrolls on its own. Column titles are centered.

## 1.0.1

- Uploading a resume (or saving the context) failed with "it's open in another program" when the app had no resume
  folder yet; the folder is now created. Other save errors now say what actually went wrong.
- The import also picks up a resume or context put straight into the import folder (not only in an `ai` folder).

## 1.0.0

- First version of JobScraper as a Home Assistant app: the web UI in the sidebar (ingress), data in /data, notifications
  through this Home Assistant's notify actions, three sensors, the Anthropic API key in Settings or the app's options,
  your own site templates in the app's config folder, and a one-time import of the PC version's data.
