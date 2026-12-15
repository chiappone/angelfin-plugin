# Branding (AngelFin mark)

## Plugin UI logo (embedded data URI)

Both plugin UI surfaces embed the same 128×128 PNG data URI
(`docs/`-external source: marketing export `AngelFin Halo Leaf Icon.png`, 1254×1254 RGBA,
transparent background — mint `#6fecbf` wings + lavender halo):

- `src/AngelFin.Plugin/Api/AngelFinDashboard.css` → `.topbar-logo .logo-mark` (`background:url(data:image/png;base64,…)`)
- `src/AngelFin.Plugin/Configuration/AngelFinSettingsPage.html` → `<img class="af-logo" src="data:image/png;base64,…">`

Regenerate from the marketing PNG: drop near-transparent edge pixels (`alpha > 8` bbox),
crop, centre on a square canvas with ~4% padding, resize to 128×128 (LANCZOS), save PNG
`optimize=True`. Base64 length ≈ 18 KB; replace BOTH occurrences and assert each occurs once.

## Dashboard sidebar icon (white mark instead of the gear)

Jellyfin renders `PluginPageInfo.MenuIcon` as a Material Icons ligature inside
`a[href*="configurationpage?name=<Name>"] .material-icons` (MUI `Icon`), so it cannot carry
a custom image. Replace it with server-level **Branding → Custom CSS**
(`config/branding.xml` `<CustomCss>`, served publicly at `/Branding/Configuration` and
`/Branding/CSS`, injected by jellyfin-web's `CustomCssInjector` on every route):

```css
/* AngelFin — white halo-leaf mark in the Dashboard plugins navigation (replaces the Material "settings" gear). */
a[href*="configurationpage?name=AngelFinSettings"] .material-icons {
  --afMark: url("data:image/png;base64,<96×96 white-alpha silhouette>");
  font-size: 0 !important;
  width: 1.5rem !important;
  height: 1.5rem !important;
  display: inline-block;
  background-color: currentColor;
  -webkit-mask: var(--afMark) center/contain no-repeat;
  mask: var(--afMark) center/contain no-repeat;
}
```

Same pattern Moonfin uses for `configurationpage?name=Moonbase` in `index.html`.
White silhouette = same cropped square, `putalpha(alpha)` on a white RGBA canvas, 96×96.

Apply/read back via the Jellyfin API (admin token from `ApiKeys` table):
`GET /System/Configuration/branding` → set `CustomCss` → `POST /System/Configuration/branding`.
Back up `config/branding.xml` first; no server restart needed (web clients need a reload).
