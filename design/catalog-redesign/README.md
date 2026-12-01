# Catalog and Live apps redesign (design for the website build issue)

Design source for the automaton.monster pages Catalog, Catalog app, Live apps and Live app.
Owner-approved mock canvas (Claude design): the `.dc.html` files in `mock/` are its exact source.
Read them as HTML: layout, colours, fonts and copy are inline styles; `<dc-import name="SiteHeader">`
means "the website's existing header" (`src/automaton-vue/src/components/PublicSiteHeader.vue`), `SiteFooter` the
existing footer (`AppFooter.vue`). The `<script>` blocks hold sample data only.

| File | Page |
|---|---|
| `mock/Main.dc.html` | `/catalog`: three options in tabs (A icon cards, B screenshot cards, C category shelves) |
| `mock/AppDetails.dc.html` | `/catalog/<app>`: Harbour as a catalog app |
| `mock/Live.dc.html` | `/live`: live apps, same card as option B |
| `mock/HarbourDetails.dc.html` | `/live/<app>`: Harbour as a live app |

`images/`: Harbour's real thumbnail and screenshots from production, used in the mocks.
`before/`: what Shelf Keeper and Front Keeper show today, and the website's Use cases cards the style follows.

Tokens (from `src/automaton-vue`): paper `#fdfdfb`, panel `#f3f2ee`, ink `#17181c`, soft `#55565e`, line `#e2e0da`,
signal `#f26a1b` (text on it is ink), signal-ink `#a23d05`, brand-wash `#fdeee4`. Display font Bricolage Grotesque,
body Instrument Sans, mono IBM Plex Mono.

## Live apps: follow the original store page

`mock/Live.dc.html` now follows the original store page the owner liked (`before/original-store-live-apps.png`): eyebrow "Public apps · this server", headline "Apps running on **automaton.monster**", search "apps, creators or categories", category pills, "N apps" count, cards with the thumbnail on top, name with an "Open to use" pill, a three-line summary and "Creator · Category" in mono, and a "Want your app here?" band. Its source still exists in git: `git show 5ecec3046^:src/automaton-store-vue/src/views/AppsView.vue` (and `AppMarketplaceDetailView.vue` for the app page). Reuse it, inside the website's header and footer.

## Paging

No infinite scroll. All apps up to 24; past 24 a "Show more" button adds 24 more and the address keeps it (`?show=48`). Filters apply first.
