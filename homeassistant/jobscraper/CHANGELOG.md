# Changelog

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
