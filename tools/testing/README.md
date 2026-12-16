# Test helpers

Run JobScraper against local stand-ins so tests cost nothing and touch no real service or data.
Always use a scratch copy of the built app with a *copy* of the data, never `src/JobScraper/output`.

* `fakes.py PORT [START]`: a fake career site (`GET /site/jobs.json`, one more job per request, starting at START;
  `GET /drop?ids=1,2` hides jobs), a fake Claude API (`POST /v1/messages`, rates titles with fixed rules), a fake Home
  Assistant webhook (`POST /api/webhook/ID`; IDs containing "fail" answer 500), and a recorder for any other POST.
  `GET /received` shows what arrived.
  Point the app at it with `ANTHROPIC_API_KEY=anything ANTHROPIC_BASE_URL=http://127.0.0.1:PORT` and a site template
  whose URL is `http://127.0.0.1:PORT/site/jobs.json` (`--Scraper:SitesDirectory=...`).
* `make_testfiles.py APPDIR`: sample resume (.docx), context.md and test uploads for the Resume & context panel.
* `memtest.py APPDIR [variant]`: starts the app (with `JOBSCRAPER_DIAG=1`) and reports memory after each step
  (idle, table loaded, AI plan, notification preview) for a few GC settings, then stops it.
