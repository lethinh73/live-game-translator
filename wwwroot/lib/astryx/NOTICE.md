Vendored, unmodified CSS/font assets from Astryx (https://github.com/meta/astryx),
Meta's open-source design system, MIT licensed. Only `reset.css` (from
`@astryxdesign/core`) and `theme-gothic`'s `theme.css`/`fonts.css`/fonts are
included — the full `astryx.css` component stylesheet (314KB, styles for ~174
React components) is deliberately omitted since this app uses plain Razor
markup, not Astryx's React components.

Theme: `gothic` (dark-only; "Manufacturing Consent"/"UnifrakturMaguntia"
blackletter display font + Fustat body/heading, picked via
`npx astryx theme list` / `theme add gothic` to match the app's JRPG mood).
Swapping to a different bundled theme is just copying its
`theme.css`/`fonts.css`/fonts over these and updating the `data-astryx-theme`
attribute in Components/App.razor — every theme exposes the same token names
(`--color-*`, `--radius-*`, `--font-family-*`), so wwwroot/css/plt.css itself
needs no changes.
