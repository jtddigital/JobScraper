# JobScraper

JobScraper checks about 300 pharma career sites on a schedule, keeps every job it finds, rates new job titles against your
resume with Claude, and tells your phone about the ones that match. Open it from **Jobs** in Home Assistant's sidebar.

## Installing

1. Add this repository to Home Assistant: open
   [this link](https://my.home-assistant.io/redirect/supervisor_add_addon_repository/?repository_url=https%3A%2F%2Fgithub.com%2Fjtddigital%2FJobScraper) (it opens your Home Assistant), or go to **Settings › Apps › App store**, open the menu (⋮),
   select **Repositories** and add `https://github.com/jtddigital/JobScraper`.
2. Find **JobScraper** in the app store and select **Install**. Home Assistant downloads the ready-built image for your
   machine (amd64 or aarch64, about 100 MB to download).
3. Turn on **Show in sidebar**, then **Start**. Open **Jobs** in the sidebar.

New versions show up as updates in the app store.

### As a local app instead

To run changes of your own, build it on your Home Assistant machine: run `python tools/ha/package.py` on your PC and copy
`dist/ha-app/jobscraper/` into Home Assistant's `local_apps` folder (Samba share or Terminal & SSH), then select **Check
for updates** in the app store and install it from **Local apps**. That copy has no `image`, so Home Assistant builds it:
roughly 3-5 minutes on an Intel/AMD machine and 10-20 minutes on a Raspberry Pi 4 or 5 (it downloads the .NET SDK, about
1 GB, and compiles JobScraper). Use **Rebuild** after copying in changes without a new version number.

## Your Anthropic API key

The AI features (title screening and job analysis) need an Anthropic API key. In the app, open **Settings** and paste
your key (from the Claude Console, under **API keys**). The page shows only its last 4 characters afterwards, and **Check
key** verifies it for free. Alternatively, enter the key in the app's **Configuration** tab (*Anthropic API key*); a key
saved in Settings wins over that one.

## Adzuna job search (optional)

Adzuna gathers job listings from many job boards and has a free API for personal job searching. Create an app at
developer.adzuna.com, then enter its **app ID** and **app key** in the app's **Settings** (or in the **Configuration**
tab: *Adzuna app ID* and *Adzuna app key*; ones saved in Settings win), and add your searches there. Their jobs come in
as the company *Adzuna*. A job that's already in your list from a company's own site isn't added again, and when a
company site later lists a job Adzuna found first, the company's copy replaces it.

## Options

| Option | |
|---|---|
| Anthropic API key | Optional; the Settings panel is the main place for it. |
| Log level | `debug`, `info` (default), `warning` or `error`. |

## Notifications

Under **Automation**, add an automation and choose **Home Assistant (this instance)** as the service: JobScraper calls one
of your notify actions directly (for example `notify.mobile_app_your_phone`), with the automation's name as the title.
Tapping the notification opens the posting. No webhook or Home Assistant automation is needed. The webhook service and
the others (ntfy, Pushcut, Pushover, IFTTT) work as on the PC.

JobScraper also keeps three sensors up to date: `sensor.jobscraper_new_jobs_today`,
`sensor.jobscraper_new_high_matches_today` and `sensor.jobscraper_last_scrape`.

## Moving your data over from the PC

1. **Stop JobScraper on the PC** first (only one copy may scrape: two copies would record and notify everything twice).
2. Copy, from `src/JobScraper` on the PC, `output/jobscraper.db` (or the whole `output` folder) and the `ai` folder
   (resume, context and their history) into a new folder **`import`** in the app's config folder: with the Samba share
   that's `addon_configs/local_jobscraper/import/`. (`/share/jobscraper-import/` works too.)
3. Start (or restart) the app. It imports the folder once, then renames it to `import.imported-<time>`. A database the app
   already had is kept beside the new one as `jobscraper.db.before-import-<time>`.

The API key isn't imported: enter it in **Settings**. Your automations come along, including any that send to a Home
Assistant webhook; switch them to **Home Assistant (this instance)** if you like.

## Your own sites

The easiest way is the **Companies** screen: it lists every company with its jobs and problems, and *Add a company*
finds the job board from a URL, a careers page or (with *Find with AI*) a web search, tries it, and adds it. What you add
or change there is kept in the app's database, so it survives updates.

You can also put site templates (`*.json`) in `sites/` in the app's config folder (`addon_configs/local_jobscraper/sites/`), and
presets in `presets/`. A site with the same name as a built-in one replaces it. They're re-read every 30 seconds.

## Data and backups

Everything JobScraper keeps is in the app's data folder: the database (jobs, AI results, automations, the API key), your
resume and context with their history, and exports. Home Assistant's backups include it. `jobs.csv` there is rewritten
every 10 minutes when something changed.

## Security

The page has no login of its own: it's only served through Home Assistant (ingress), which handles the login, and it
answers no other address. The app exposes no port.
