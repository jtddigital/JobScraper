# Changelog

## 1.0.1

- Uploading a resume (or saving the context) failed with "it's open in another program" when the app had no resume
  folder yet; the folder is now created. Other save errors now say what actually went wrong.
- The import also picks up a resume or context put straight into the import folder (not only in an `ai` folder).

## 1.0.0

- First version of JobScraper as a Home Assistant app: the web UI in the sidebar (ingress), data in /data, notifications
  through this Home Assistant's notify actions, three sensors, the Anthropic API key in Settings or the app's options,
  your own site templates in the app's config folder, and a one-time import of the PC version's data.
