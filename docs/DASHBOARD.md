# AngelFin Dashboard (PLG-025) — navigation + Moonbase restyle

## Dashboard navigation integration

AngelFin registers two standard Jellyfin plugin configuration pages via
`IHasWebPages.GetPages()` on `AngelFinPlugin` (the same mechanism Intro Skipper
uses on Jellyfin 12.x):

| Page name         | DisplayName        | EnableInMainMenu | Purpose |
|-------------------|--------------------|------------------|---------|
| `AngelFinSettings`| AngelFin Settings  | true             | Standard plugin config form (all `PluginConfiguration` fields), served at `/web/configurationpage?name=AngelFinSettings` |
| `AngelFin`        | AngelFin Dashboard | true             | Dashboard-sidebar nav item; embedded page meta-refresh/JS-redirects into the plugin management UI at `/AngelFin` |

Mechanism: jellyfin-web's dashboard drawer (`PluginDrawerSection`) calls
`GET /web/configurationpages?enableInMainMenu=true` and renders one nav item per
page under **Dashboard → Plugins**, linking to
`/configurationpage?name=<Name>`. The `AngelFin` page then redirects to
`/AngelFin`, where the plugin's own MVC surface (`AngelFinDashboardController`)
serves the full management UI. Pages are embedded resources in the plugin DLL
(`Configuration/AngelFinSettingsPage.html`, `Configuration/AngelFinDashboardPage.html`).

## Management UI (`GET /AngelFin`)

Server-rendered, styled with the Moonbase design language (tokens mirrored from
the Moonbase plugin's theme: bg `#0f1117`, surface `#1a1d27`, border `#2a2d3a`,
text `#e2e2e2`, dim `#8a8d9a`, accent `#00a4dc`, 6px radius, 13px system-ui).
Stylesheet served as a static file from the plugin at `GET /AngelFin/styles.css`
(embedded resource `Api/AngelFinDashboard.css`).

Layout:

- **Topbar** — AngelFin logo mark + title, status pills: enforcement mode
  (ok=green when `enforce`, warn=amber otherwise), loaded filter count, pending
  binding count, and a link to the plugin settings page. Icons are inline SVG
  (no external font dependency).
- **Filters** (card) — table of loaded filter documents: filter id, revision,
  work (title/year), edition, match status as status pills
  (`confirmed` ok / `pending` warn / `unmatched` neutral), bound edition, and
  per-category coverage pills (ok/warn/neutral).
- **Bindings — pending unconfirmed matches** (card) — pending candidates with
  detected ids/runtime and candidate revisions; Accept (`btn-p`, accent) and
  Reject (`btn-danger`) buttons post the PLG-024 form endpoints
  `POST /AngelFin/bindings/accept` / `POST /AngelFin/bindings/reject`.
- **Preferences** (card) — one fieldset per server user plus a manual-entry
  fieldset; mode select, per-category checkboxes, severity floor, user seek
  grace ms; Save posts `POST /AngelFin/prefs/save` (PLG-030 store).
- **Activity** (card) — last 50 enforcement events from the in-memory ring
  buffer, with `executed` (ok) / `report-only` (warn) pills.

All previous functionality (four sections, binding accept/reject form POSTs,
prefs save, activity ring buffer) is unchanged — markup and classes only.
