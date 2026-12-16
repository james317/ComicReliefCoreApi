# Backlog

This tracks features that have been prototyped conversationally (built as
one-off scripts and self-contained HTML reports, not as real app code) plus
bugs found along the way, so future implementation work doesn't have to be
re-derived from scratch. Update this file whenever a new feature request
comes in or a bug gets fixed.

## Naming: keep "comic-relief" scoped to backend code, not the public app

Deliberate split, confirmed 8/31/2026: `ComicReliefCoreApi` (repo name,
`.csproj`/`.sln`, every C# namespace) is the backend's own internal
identity - it should never become the name a user sees or the public
container/deployment identity. `"If You Pull, Don't Miss"` is the actual
product name (PWA manifest `name`/`short_name`, browser tab title,
splash screen).

The one place this took a real fix rather than just being descriptive:
`fly.toml`'s `app` name doubles as the live container name *and* the
default URL (`{app}.fly.dev`), and it was `comic-relief-api` - meaning
the backend's internal name was leaking into the public-facing
deployment identity. Renamed to `if-you-pull-dont-miss` so the
container/URL carries the product name instead. The GitHub Actions
workflow reads the app name from `fly.toml` dynamically, so it needed no
change; README.md's Fly CLI examples were updated to match.

**Sharper split, 8/31/2026:** the user's own framing is "comic-relief
api has no business logic - just backend operations for DCBS and the
data layer; the app is 'If You Pull, Don't Miss', contains all business
logic, and heavily uses the comic-relief api." That's a real code-layer
distinction, not just a display-name one, and the pull-list feature
initially violated it: `PullListService` (the search-then-fall-back-to-
order-form-then-verify *algorithm*) was sitting in the same project as
`DcbsClient` (pure DCBS operations, no decisions). Split into three
projects, still one deployed process/container (one Fly app, one
Docker image - see the question below about why not two services):
- `ComicReliefCoreApi.Api` - "comic-relief api" proper. `DcbsClient`,
  `ComicReliefDbContext`, the `PullListEntry`/`PullListAddAttempt`
  models, `DcbsOptions`. No decisions get made in this project - it
  only executes operations it's told to.
- `ComicReliefCoreApi.App` - "If You Pull, Don't Miss" business logic.
  `PullListService` (the actual algorithm) and `TitleNormalizer`
  (title-matching is a judgment call, not a raw operation). References
  `.Api`, never the other way around.
- `ComicReliefCoreApi` (unchanged name) - the one web host: `Program.cs`,
  `Controllers/`, `wwwroot/`. Wires up both layers via DI but shouldn't
  itself accumulate business logic or DCBS/data code as new features
  land - new decision-making goes in `.App`, new raw operations in
  `.Api`.

Chose one process over two genuinely separate deployed services
(separate Fly apps talking over HTTP) deliberately: this is a
single-user hobby project, and a real network hop between "api" and
"app" would add cost, latency, and a second thing that can
independently break, for a separation that's really about code
organization, not scaling or independent deployability. Revisit only if
a real reason to deploy them separately shows up later.

## DCBS pull-list automation — reverse-engineered contract

Goal: script "add to pull list" attempts instead of clicking through items
one by one, and understand exactly why an attempt succeeds or fails. This
was reverse-engineered live against the real site (authenticated, using a
session cookie the user extracted from their own browser and shared for
this purpose) rather than guessed. Confirmed mechanics:

**Two separate concepts: "order" vs "cart".** Each month's order (e.g.
`982026` for August 2026) is its own object at `/account/order/{id}`. It
starts locked after the stated due date ("has passed for full editing")
but stays open for *additions only* until next month's catalog goes live.
Only one order can be in this "open" state at a time — opening another
order's edit mode closes the current one. The separate `/cart` page (keyed
by the `DCBSCart` cookie) is a smaller staging concept and read 0 items
even while the order had 39 lines — the relationship between the two
still isn't fully pinned down (see open question below).

**Opening an order for edits:** `GET /order/editorder/{orderId}` (called
by clicking "Edit Order" on the order page) — this is a plain link, not a
form post, and just needs valid auth cookies. It redirects (302) back to
`/account/order/{orderId}`, which then renders "This order is currently
open for additions only."

**Adding an item:** `POST /ajax/AddToCart`, form-encoded body
`productId=<internal id>&quantity=<n>`, JSON response. This is the single
endpoint behind both the big "Add To Cart" button and every small
thumbnail "Add to cart" link on a product page — same payload shape
either way. **No anti-forgery token is required in the body** — despite
the page carrying a `__RequestVerificationToken` cookie, the add-to-cart
JS never reads or sends it, so a valid session cookie alone is
sufficient. This was confirmed by reading the actual minified JS in
`/bundles/app` rather than guessing.

**Critical gotcha:** `productId` is DCBS's own internal numeric ID (e.g.
`879257`), not the public SKU code (e.g. `AUG254492`) used everywhere
else on the site (URLs, order history, our own scraping). It's exposed
as the `data-val` attribute on the button/link element — a scraper must
pull this per-item from each product page; the SKU code alone won't work
as the request parameter.

**Confirmed failure/success signal:** on failure the JSON response
carries an `error` string, which the page surfaces as
`alert("Unable to add item to cart. " + error)`. This means DCBS
generally tells you *why* in plain text — a script should read and log
`response.error` directly rather than trying to infer failure from HTTP
status or a disabled-button heuristic.

**Confirmed hard-block case:** a button rendered with classes
`cartbuttoninactive instock` doesn't even attempt the request — clicking
it just shows a local alert: *"In-stock products can not be added to
existing orders. Please close the order edit to add this item to your
cart."* So genuinely in-stock (ships-now) inventory and preorder
additions can't be mixed while an order is open for edits. Not yet
observed live: every back-issue and in-stock-category item checked this
session (including a stale relisted item and a true in-stock-section
item) still rendered as an active, clickable `cartbutton` — so this
inactive state is narrower than "anything under /instock" and needs
more live examples to characterize precisely.

**Useful side-finding, not part of the add mechanism:** a relisted
back-issue keeps the SKU code from whenever it was *originally*
solicited (e.g. `AUG254492` — the "25" is 2025 — showing up in the
August *2026* catalog with "Expected Ship Date: 10/8/2025"). A SKU whose
embedded year/month doesn't match the current solicitation month is a
reliable, cheap stale/relist detector — arguably more reliable than
scraping the "notice" banner text, and worth using as a second signal in
`pull-list-matches` alongside it.

**Live end-to-end test (8/30/2026):** added *Vampirella vs Darkstalkers
Special #1 Cvr E* (product code `AUG2670894`, internal `productId`
`907470`) to the open August order via `POST /ajax/AddToCart`, confirmed
it landed in both `/cart` and `/account/order/982026` immediately
(subtotal moved to $127.60), removed it via `GET /cart/delete/{productId}/page/1?returnRoute=/Cart`,
and confirmed the order was back to exactly its original 39 lines and
$123.71 subtotal. This resolves the first two open questions below and
gives a real success-response shape to code against:

```
POST /ajax/AddToCart
Body: productId=907470&quantity=1
-> 200 {"count":1,"subtotal":"$3.89","products":[{"ProductCode":"AUG2670894","Title":"...","Qty":1,"Url":"/product/..."}]}

GET /cart/delete/907470/page/1?returnRoute=/Cart
-> 200, item gone from both /cart and the order immediately
```

Note the success shape has no `error` key at all — a script should
treat `error` present-and-non-empty as failure and anything else
(a `count`/`products` body) as success, rather than keying off HTTP
status, which is 200 either way.

**Resolved:** `/cart` is not a separate staging area — `/ajax/AddToCart`
writes directly into whichever order is currently open for edits, and
`/cart` is just a live view of that same order. The removal link
(`.deletecartitem`, confirmed real markup) is
`GET /cart/delete/{productId}/page/1?returnRoute=/Cart` — a plain GET,
same as `editorder`, no antiforgery token needed.

**Still open before this becomes a real script:**
- The exact rule for when a button renders `cartbuttoninactive instock`
  vs a normal active `cartbutton` — not yet observed on a real item;
  every item checked so far (a stale relisted back issue, a true
  in-stock-section item, and a normal current solicitation) all
  rendered as active `cartbutton`.
- Rate limits / bot detection: DCBS's ToS almost certainly doesn't
  contemplate scripted cart mutations. Any real implementation should
  throttle to human-like pacing (one add at a time, real delays) rather
  than firing requests in parallel.
- Session lifetime: the `.ASPXAUTH` cookie used for this investigation
  will expire eventually (forms-auth tickets are time-limited) — a real
  implementation needs either a re-login flow or an accepted manual
  cookie-refresh step each time it's used.

### The persistent pull list is a *separate* mechanism from the cart/order

Everything above is about adding an item to one month's order. That's a
nice feature, but it's not what actually matters long-term: DCBS has a
**separate, persistent pull list** (`/account/pulllist`) that it uses to
auto-populate every future month's draft order by cross-referencing new
solicitations against titles on that list. Keeping *that* list accurate
means DCBS does the month-to-month reconciliation work itself — our app
only has to handle the residual titles DCBS's own pull list won't hold
onto. This is a materially different and more valuable target than
scripting cart adds.

**Ground truth confirmed (8/31/2026):** fetched `/account/pulllist`
directly (227 real entries, each `{seriesTitle, qty, id}`) and diffed it
against every title in the 8/29 order. Once titles are normalized (DCBS
internally strips "The" and apostrophes — its list has "Twilight Zone"
and "X-Men 97", not "The Twilight Zone" / "X-Men '97"), this ground
truth **matches our local `docs/pull-list.csv` "Unsticky" categorization
almost exactly** — strong validation that the local list's manual
sticky/unsticky calls have been accurate.

**Adding a new series to the persistent list — two different mechanisms found:**

1. `/account/pulllist` page's own search-and-add flow:
   `POST /ajax/PullListSearch` with `{search: <term>}` returns a results
   table of `{seriescode, seriestitle, currentIssueText}` rows (HTML
   fragment, not JSON). Search is a plain substring/word match, not
   fuzzy — e.g. "American Caper" and "Rocketeer" return nothing even
   though the multi-word "The" search returns 105 unrelated rows. Then
   `POST /ajax/AddPullListItem` with `{seriesCode, qtyToAdd, title}` ->
   `{"success":true}` or `{"success":false,"errorMessage":"..."}`.
   Removal is `POST /ajax/DeletePullListItem` with `{id: <plid>}` ->
   `{"success":true}`.

2. The order page's own embedded form,
   `POST /Account/UpdatePullListFromOrder/{orderId}`, with one
   `pulllistqty`+`productcode` field pair per order line (positional,
   not indexed — same repeated-field-name pattern as the cart form).
   This references items by their per-issue `AUG...` product code
   instead of the series-level code, so it may route through different
   server logic. **Not yet confirmed working** — see below.

**Confirmed genuinely-not-addable series (the real "why can't I" answer
for these, independent of any bug):** American Caper, The Rocketeer,
Batman/Superman: World's Finest, and the Vampirella vs Darkstalkers
one-shot have **no series record at all** in DCBS's pull-list search —
searched under every reasonable term (full title, first word, last
word). Also not findable, and not expected to be — none are real
per-issue "series": Marvel Previews, DC Connect, Dark Horse Monthly
Catalog, IDW Monthly Title Catalog (free catalogs), and Cult-De-Sac
(tried multiple hyphen/spacing variants, still nothing). These titles
must stay on our own external unsticky list indefinitely (or until DCBS
adds them to its own catalog) — no amount of retrying will make them
stick, because there's nothing there to stick to.

**Confirmed live server bug (8/31/2026), and the real explanation for
"the add button sometimes seems disabled":** searched and found real
series records for 5 order titles not yet on the pull list — Doom
Patrol (`761941398242`), Filthy Lambs (`601961405479`), Crowbound
(`709853045861`), Black Tower: The Raven Conspiracy (`761941390802`),
and Pathfinder Vampirella (`725130367389`, stored as "Pathfinder /
Vampirella: Blade of Darknes"). All 5 use DCBS's newer 12-13 digit
GTIN/UPC-style series codes. Attempting `AddPullListItem` with any of
them returned a raw, unhandled **HTTP 500** — not DCBS's normal graceful
JSON failure shape. To isolate the cause, the same call was retried with
a short, legacy-style series code (`149028`, 6 digits) picked from an
unrelated search result, purely as a technical probe — it succeeded
cleanly (`{"success":true}`), and was immediately removed again via
`DeletePullListItem` to leave no trace. That strongly points to a
32-bit-integer overflow server-side: **the long codes are too large for
an `Int32`**, and the server throws instead of validating and returning
a friendly error. Critically, the page's own JS `error:` callback on
this endpoint only does `console.log` — never an `alert()` — so a real
user clicking "Add" on one of these newer-catalog series sees **no
feedback of any kind**, success or failure. That almost certainly *is*
the "sometimes the add button seems disabled" experience: the button
works, the click fires, the server silently 500s, and nothing visibly
happens either way.

**Resolved (8/31/2026): route 2 works.** The user tried the manual
workaround — typing `1` into the order page's "Pull List" column for
all 5 titles and clicking "Update Pull List" — and got no visible
feedback either way (confirming this page also gives zero UI
confirmation on success, same silence problem as route 1's missing
`alert()`). Re-fetching `/account/pulllist` directly settled it: entry
count went from 227 to 232, with fresh distinct plids for all 5 —
`Doom Patrol` (707339), `Filthy Lambs` (707338), `Crowbound` (707340),
`Black Tower The Raven Conspiracy` (707341), and `Pathfinder /
Vampirella: Blade of Darknes` (707337). **So `UpdatePullListFromOrder`
correctly resolves product-code-to-series internally and sidesteps
whatever throws on the long codes in `AddPullListItem`.** This is the
route worth building into a real implementation — `AddPullListItem`
should be avoided entirely for any series using a long code, or at
minimum wrapped in a fallback to this order-form path on a 500. Also
worth reporting the raw 500 to DCBS support separately, independent of
our own workaround, since a real user hand-clicking "Add" on one of
these series gets nothing and no explanation.

Updated `docs/pull-list.csv`: all 5 moved from `Unsticky` to `Sticky`,
each annotated with its new plid. Filthy Lambs carries an extra note —
it's a 5-issue limited series, so it should be manually removed from
the DCBS pull list once #5 ships rather than sitting there indefinitely
with nothing left to solicit.

**Swept the rest of the Unsticky list (8/31/2026)** — tried every
remaining unsticky title the same way, split by whether it was actually
a line item in order 982026:

*In the order, tried via `UpdatePullListFromOrder`:* DC Connect, Marvel
Previews, IDW Monthly Title Catalog, World's Finest, The Rocketeer,
American Caper, Cult-De-Sac. **None stuck** — pull-list count stayed at
232 after submission (previous 5 additions confirmed still intact, so
the submission itself is safe/idempotent for unrelated rows). This is a
stronger result than the earlier search-based failure: since the
order-form route resolves a product code to its series entity through
different server logic than `AddPullListItem`/`PullListSearch` and
*still* found nothing to attach a pull-list entry to, these titles have
no backing series record in DCBS's system at all — not a search-index
gap, not a code-format bug. They're permanently unaddable via any
mechanism found so far and have to stay on manual unsticky tracking.
(Denver was deliberately skipped — its series just finished with #3 of
3, so there'd be nothing left to auto-solicit even if it could be added.)

*Not in the order at all* (so no product-code line to submit):
Warhammer, Sisterhood, Vampirella Archives, John Le Carré's The Circus,
Deluge, Die!Namite, Vampirella vs. Red Sonja Red City. Checked the only
route available to them — `PullListSearch` — under several term
variants each; none returned a relevant match (a few returned unrelated
Vampirella hits, most returned nothing at all). Consistent with all of
them being flagged "never seen in 4+ months of orders" — they appear to
have dropped out of DCBS's currently-solicited catalog entirely, which
would explain why neither the sticky pull list nor its search can find
them. Same verdict: unaddable right now, manual tracking only, revisit
if one of them turns up newly solicited again.

**Net result:** of the 16 non-complete unsticky titles that existed
before this session, 5 are now genuinely sticky on DCBS's own pull list
(no longer our problem to track month-to-month) and 11 are confirmed,
not just assumed, permanently unaddable — either no series record
exists at all, or the title hasn't been solicited recently enough to
appear anywhere in DCBS's own systems. `docs/pull-list.csv` reflects
per-title findings so this doesn't need re-investigating later.

**Pruned (8/31/2026):** removed `The Nice House By The Sea` (#12 of 12)
and `Denver` (#3 of 3) from `docs/pull-list.csv` entirely — both series
finished, so there's nothing left to track or solicit and no reason to
keep them on the unsticky list going forward.

**Found and removed a duplicate entry:** `Vampirella Archives` (no
"TP") had been sitting on the unsticky list, flagged dormant — but
DCBS's general catalog search for "Vampirella Archives" turns up
exactly one product line, `Vampirella Archives TP` (currently Vol. 08,
the one in the 8/29 order), which is already `Sticky`. Per the user:
this was very likely their own earlier attempt to add the series to
sticky that failed for some reason, followed by manually noting an
incomplete-named version on the external unsticky list rather than
retrying. Removed the duplicate row — the real series is already
correctly tracked under its sticky entry.

**`Sisterhood` confirmed and removed (8/31/2026):** per the user, this
is the same series as the sticky `Sisterhood A Hyde Street Story` —
another incomplete-name duplicate from the same original mistake
pattern. Removed from `docs/pull-list.csv`.

**`Vampirella vs. Red Sonja Red City` confirmed and removed
(8/31/2026)** — the user didn't remember either way, and DCBS's search
couldn't settle it since both names are dormant. Resolved with a
different technique: grepped every past order (all 20, back to
909945) for "red sonja". Found exactly one hit across the user's entire
order history — `Vampirella vs Red Sonja Red City #1` (product code
`JUN264649`, ordered 6/16/2026). No un-subtitled "Vampirella vs Red
Sonja" purchase exists anywhere. Combined with DCBS's established habit
of truncating subtitles on the persistent pull-list display (same
pattern as "Twilight Zone" and "X-Men 97" above), this is conclusive:
the sticky `Vampirella vs Red Sonja` entry (plid `645469`) *is* this
Red City series, just displayed short. Removed the duplicate.

**General technique worth keeping:** when a live DCBS search can't
disambiguate two similar names because both are currently dormant,
grep the full order history for the distinguishing word(s) instead —
whatever the user actually bought last is definitive, and DCBS's
persistent-list display can't be trusted for anything more than a
simplified/truncated series name.

### Full order-history census (8/31/2026)

The original reconciliation (start of this session's work) was scoped
to "Apr-Jul 2026" order history, plus this session's own sweep of the
August order — 5 of the account's 20 total orders. Order history
actually goes back to **1/29/2025** (order `909945`), roughly monthly,
so 15 months (Jan 2025-Mar 2026) had never been checked against the
pull list at all. Prompted by the user asking whether this was worth
doing, fetched all 20 orders (694 line items total), extracted a
series name per item (stripping issue numbers, cover variants, format
suffixes), and diffed against every title in `docs/pull-list.csv`
(normalized, with containment matching to absorb "The"/apostrophe/
subtitle differences).

Of 139 distinct series across the full 20-order history, only 6
recurring (2+ orders) titles didn't match anything on file:
- `Nice House By The Sea`, `Denver` — expected; both were deliberately
  pruned this session for being complete.
- `Solomon Kane The Serpent Ring`, `The Last Day(s) of H.P. Lovecraft`
  — false positives from imperfect title-matching; both already
  tracked (as `Solomon Kane Serpent Ring` and `The Last Days of Hp
  Lovecraft`, both Sticky).
- `Zatanna` — a real gap, but the series completed at #6 of 6 back in
  May 2025 (over a year ago). Nothing to add or fix, just confirms it
  fell through the cracks of documentation at the time.
- **`Devil On My Shoulder`** — the one real, actionable finding. Ran
  #1-4 (Aug-Dec 2025) with no "of N" ever printed, then nothing since.
  **Resolved (8/31/2026):** fetched the full solicitation text for #4
  (`DEC254055`) directly — *"Join us for the final issue of Devil on My
  Shoulder... A new dark horror **four issue series**... Series
  finale!"* Always planned as a 4-issue mini by Kyle Starks and Piotr
  Kowalski; it concluded exactly on schedule. Not a cancellation or a
  quiet drop — the "of 4" just never made it into the cover-listing
  title, which is why the "of N" heuristic missed it. Pruned from
  `docs/pull-list.csv` entirely, same as Nice House By The Sea and
  Denver — nothing left to track.

**Conclusion for the user's question:** a full historical re-audit was
worth doing once, but turned up only one real, actionable gap out of
~20 months and 694 line items — the existing Apr-Aug monthly-sweep
habit (check each new order as it's placed, the way August was handled)
is sufficient going forward. No standing need to re-run this full
20-order census again; a fresh order needs checking against the list
once, not the whole history re-checked every time.

Needs the user's own memory/judgment to resolve, the same way they
settled the Vampirella Archives case — DCBS's own data doesn't
disambiguate either of these right now.

### Old (already-shipped) orders support pull-list adds too

Tested whether `UpdatePullListFromOrder` only works on the currently
"open for additions" order, or on any past order. **It works on old,
already-filled orders too** — the same form is present on order
975866 (July 2026, order date 7/12/2026, long since shipped), and
submitting it worked exactly like the current order.

Test case: the user only ever buys **Gatchaman in TP** (trade
paperback), never single issues. `PullListSearch` for "Gatchaman" only
turns up one series (`150840`), tied to the single-issue periodical
(`Gatchaman #22`); searching "Gatchaman TP" directly returns nothing at
all. Adding the single-issue series would have been wrong — it would
have started auto-soliciting individual issues the user doesn't want.

Submitted the July order's own TP line item (`JUL2671008`, Gatchaman TP
Vol 04) through `UpdatePullListFromOrder` instead, as a reversible
probe. **It landed as a distinct `"Gatchaman TP"` pull-list entry**
(plid `707346`) — a different series from the single-issue one search
had found. So the order-form route is more format-aware than the
search box: it resolves a specific purchased product to its correct
underlying series (TP vs. periodical), even when that series isn't
independently searchable by name. Kept rather than removed, since it
appears to correctly track the format the user actually buys — moved
from `Seen in orders only` to `Sticky` in `docs/pull-list.csv`.

**Implication for a real implementation:** when a title is bought in a
non-single-issue format (TP, HC, etc.), prefer resolving its series via
a specific already-purchased product's product code (through
`UpdatePullListFromOrder`, current or past order) over the generic
`PullListSearch` + `AddPullListItem` flow — the latter may only expose
the single-issue series even when a format-specific one exists
server-side.

## Shipped in the app

- **Upcoming comics feed** — `GET /api/comics/upcoming`, backed by
  `ComicVineService`. Given a year/month (defaults to today + 2 months),
  paginates the Comic Vine `/issues/` endpoint filtered by `store_date` and
  returns title/issue number/store date/cover/detail URL.
- PWA shell (splash screen, manifest, icons, western theme) for the iPhone
  Home Screen install.
- **Reliable pull-list add** — `POST /api/pulllist/add {title}` /
  `GET /api/pulllist`. The first real app implementation of the DCBS
  reverse-engineering below, rather than a scratchpad script: given a
  title, searches DCBS's pull-list index and tries adding it directly,
  skips straight to the order-form fallback when the series code matches
  the known long-code overflow pattern, and only ever declares success
  after re-fetching the real `/account/pulllist` to confirm it actually
  stuck. Falls back to a specific, stored `FailureReason` (not a generic
  error) when neither route works. `ComicReliefCoreApi.Api/Services/Dcbs/DcbsClient.cs`
  is the reusable HTTP layer; `ComicReliefCoreApi.App/Services/PullListService.cs`
  is the workflow (see the naming section above for why they're in
  separate projects); `PullListEntry`/`PullListAddAttempt` (SQLite via EF Core, persisted on a
  Fly volume — see README.md's "One-time setup for the pull-list feature")
  replace `docs/pull-list.csv` as the live source of truth going forward.
  Written without a local .NET SDK available in this session — the Docker
  build (which does have the full SDK) is the first real compile check, so
  treat this as unverified until a build actually runs.

  **First real build attempt (8/31/2026, via GitHub Codespaces) caught a
  real bug**, confirming that caution was warranted: `PullListService.cs`
  used `ILogger<PullListService>` with no `using Microsoft.Extensions.Logging;`
  and no package reference for it. It compiled fine as written because
  everything started life inside the one `Microsoft.NET.Sdk.Web` project,
  which implicitly imports that namespace *and* gets an implicit
  `FrameworkReference` to the whole `Microsoft.AspNetCore.App` shared
  framework for free. Neither applies to `ComicReliefCoreApi.Api` or
  `ComicReliefCoreApi.App` (plain `Microsoft.NET.Sdk` class libraries,
  correctly, since they aren't web projects) - the split surfaced a gap
  the original single-project build had been silently covering for.
  Fixed by adding the explicit `using` plus an explicit
  `Microsoft.Extensions.Logging.Abstractions` package reference on
  `.App`, and (proactively, same reasoning, though this one built fine as-is)
  an explicit `Microsoft.Extensions.Options` reference on `.Api` for its
  `IOptions<DcbsOptions>` usage - don't rely on a `Microsoft.Extensions.*`
  type arriving incidentally via another package's transitive dependency
  chain in a plain class library; reference it directly.

  **Confirmed fixed (8/31/2026):** `dotnet build` succeeded in the
  Codespace after pulling the fix. The pull-list feature (three-project
  split included) is now verified to actually compile, not just
  reviewed by eye - first real confirmation since it was written.

  General lesson for future class-library splits in this repo: audit
  every file for implicit-usings-covered types once it leaves a
  `Microsoft.NET.Sdk.Web` project - the base implicit usings
  (`System`, `System.Collections.Generic`, `System.Linq`,
  `System.Net.Http`, `System.Threading`, `System.Threading.Tasks`) are
  shared by every SDK type, but `Microsoft.Extensions.Logging`,
  `.Configuration`, `.DependencyInjection`, `.Hosting`, and the
  `Microsoft.AspNetCore.*` namespaces are Web-SDK-only.

- **Runtime-settable DCBS session cookie** — `GET /api/dcbs-session/status`,
  `POST /api/dcbs-session`, `POST /api/dcbs-session/revalidate`, backed by
  `wwwroot/dcbs-session.html`. The DCBS cookie used to only be settable via
  the `Dcbs__SessionCookie` Fly secret (config-time, needs a redeploy to
  change) - since it's a forms-auth ticket with a real expiry that needs
  refreshing periodically, that was real ongoing friction. Now it's stored
  in a single-row `DcbsSession` table and can be pasted in from a small
  page at any time. `DcbsClient` reads the cookie fresh from
  `IDcbsSessionStore` (`.Api`) on every request rather than fixing it at
  startup, so a new paste takes effect immediately with no restart.
  `IsSessionValidAsync` (`.Api` - a raw operation, just reports whether
  DCBS redirected to its login page) backs `DcbsSessionManager` (`.App` -
  the actual judgment call of "is this cookie any good", used both right
  after a paste and on demand via a "Check Current Cookie" button).
  `DcbsOptions.SessionCookie` and the `Dcbs__SessionCookie` secret are
  superseded by this — `DcbsOptions` now only holds `BaseUrl`.

  **How to actually get a cookie (documented here since `dcbs-session.html`
  promises this file has it, and it didn't yet):** log into dcbservice.com
  in a normal browser tab, open DevTools (F12 - identical steps in any
  Chromium browser: Edge, Chrome, Brave), go to the **Network** tab,
  reload the page, click any request to dcbservice.com in the list, find
  **Cookie:** under **Request Headers** on the right, and copy that whole
  value (a long `name=value; name2=value2; ...` string, not just one
  cookie). Paste the entire thing into `/dcbs-session.html`. Don't use a
  browser's Application/Storage tab for this - it lists cookies
  individually, and hand-reconstructing the full header string from that
  is error-prone; the Network tab's Cookie header is the exact string the
  browser actually sent. The auth cookie itself is `.ASPXAUTH` (see
  "Session lifetime" above) but the app needs the full header, not just
  that one name/value pair.

- **Pull List UI + cross-app nav + workflow-driven theming pass (8/31/2026)** —
  the pull-list backend had shipped with no UI beyond a raw API, and the
  three pages (`index.html`, the new one, `dcbs-session.html`) had no way
  to navigate between them. Decisions, tied to the user's stated 8-step
  monthly ordering cycle (catalogs → DCBS auto-cart-from-pull-list →
  variant-cover swaps → cart glance-through → #1s check → checkout →
  pull-list touch-up):
  - **`wwwroot/pull-list.html` + `pull-list.js`** — steps 1 and 8 (dogear
    from catalogs and add to sticky; catch anything new at the end) had no
    surface at all before this. Add-a-title form posts to the existing
    `POST /api/pulllist/add`; results group into three lists matching
    `PullListStatus`: **Corralled** (`Sticky` — actually confirmed stuck on
    DCBS), **Still Wanted** (`Unsticky` — shown with its stored
    `FailureReason` so the user knows what to do by hand during a catalog
    pass instead of just seeing "failed"), and **Just Rode In**
    (`Unresolved` — added but not attempted yet).
  - **Cross-reference badge on the solicitations feed** (`index.html` /
    `app.js`) — badges any solicited title already tracked on the pull list
    ("On Your List"). Directly serves steps 1–3 (recognizing a followed
    title while skimming catalogs/solicitations, before deciding whether a
    variant cover is worth chasing). **Corrected same day**: this first
    shipped with a client-side copy of `TitleNormalizer`'s matching rules
    in `app.js`, which the user correctly flagged as a business-logic leak
    into the UI layer - a future change to DCBS's naming quirks would've
    had to be updated in two places, in two languages, and could silently
    drift out of sync. Fixed by moving the decision server-side:
    `IPullListService.GetTrackedNormalizedTitlesAsync()` (`.App`) exposes
    normalized tracked titles, `ComicsController` (web host) combines them
    with `TitleNormalizer.Normalize()` (the same single source of truth
    `PullListService` itself uses) to set a new `ComicIssue.OnPullList`
    bool per comic, and `app.js` now just reads that field - no matching
    logic in the UI at all. General rule going forward: the UI layer reads
    `IPullListService`/`IDcbsClient`-shaped data through controllers and
    renders it; any comparison, matching, or status decision belongs in
    `.App` (or `.Api` for raw DCBS facts), never reimplemented in JS.
  - **Shared `.trail-nav`** — a sticky three-tab bar (Solicitations / Pull
    List / DCBS Session) added to all three pages; previously each page was
    an island with no link to the others.
  - **De-duplicated component CSS** — `dcbs-session.html` had its own
    embedded `<style>` block for buttons/textarea/status-card/message that
    only that page could use. Promoted into `styles.css` as shared classes
    so `pull-list.html` (and anything added later) gets the same button/
    card/badge language for free instead of re-declaring it per page.
  - **`Program.cs`**: added `JsonStringEnumConverter` to the controllers'
    JSON options, so `PullListStatus`/`PullListFormat`/`PullListAddMethod`
    serialize as `"Sticky"`/`"Unsticky"`/etc. instead of raw integers — the
    new pages read these directly in JS to decide which group/badge an
    entry belongs in, and a magic number would've been unreadable and
    fragile against enum reordering.
  - Kept explicit "gunfighter" copy (Corralled/Still Wanted/Just Rode In,
    "Telegraph Office" for the session page) light-touch rather than
    pervasive — the existing splash/masthead/Rye-font/flame-flicker theming
    already carries most of the visual identity; new copy just extends the
    same voice without turning functional status text into a puzzle.
  - Not yet build-verified locally (no local .NET SDK in this session, same
    situation as the pull-list feature itself) — the change to `Program.cs`
    is small (one `using` + one `.AddJsonOptions()` call) but should still
    go through the same Codespace `dotnet build` check before relying on it.

- **Archived titles + "Boot Hill" view (8/31/2026)** — after the CSV
  import landed 232 real entries, several Sticky titles were long-finished
  series (confirmed via explicit "Series complete at #X of X" notes from
  this session's order-history research, not guessed from general comics
  knowledge - deliberately excluded `Altered States: Warlords`, whose note
  only says "likely concluded... or on hiatus"). `PullListEntry.ArchivedAt`
  (nullable) hides a title from the default `/pull-list.html` view without
  touching DCBS at all - archiving is purely a display decision.
  `POST /api/pulllist/{id}/archive` / `/unarchive`; `GET /api/pulllist`
  defaults to `archived=false`, `?archived=true` shows only archived ones
  (rendered as "Boot Hill" - `pull-list.html?archived=true`, linked from
  the main page).
  **Real schema-evolution gotcha hit here:** `Database.EnsureCreated()`
  (used throughout since no `dotnet-ef` tooling exists in this session)
  only builds a schema for a brand-new database - it does **not** apply
  incremental changes to one that already has data, which the production
  SQLite file on the Fly volume now does (the 232 imported entries).
  Adding `ArchivedAt` to the C# model alone would've compiled fine and
  then thrown "no such column" against the live database. Fixed with an
  idempotent hand-written `ALTER TABLE PullListEntries ADD COLUMN
  ArchivedAt TEXT NULL` in `Program.cs`, guarded by catching SQLite's
  duplicate-column error so it's safe to run on every startup. **General
  rule going forward: any new column on an existing table needs this
  treatment (or a real tracked migration) - editing the EF model is not
  enough once production has real data.**

- **CLZ collection import, refreshable via upload (8/31/2026)** — the user
  wants a "last purchased" ship-date signal per pull-list title as an
  archiving aid, sourced from their CLZ (Comic Book Collector) export CSV rather
  than DCBS itself. DCBS was considered first but rejected as a source for
  this specific feature: it's an ordering catalog, not a comics database,
  and nothing in this session's DCBS reverse-engineering confirms it
  exposes a clean per-series issue-history-with-dates fact anywhere
  (`SearchSeriesAsync`'s `CurrentIssueText` is the closest candidate, but
  untested and blocked anyway - no DCBS session cookie has been set on the
  production deploy at all).
  New table `ClzSeriesSummary` (`.Api`) - one row per series, aggregated
  at import time to `LastReleaseDate` (max across owned issues) and
  `IssueCount`, keyed by `NormalizedSeries` (via the relocated
  `TitleNormalizer` - see below). `ClzCsvParser` (`.Api`) hand-rolls a
  quoted-CSV line reader (real CLZ exports have commas inside quoted
  fields, e.g. "Variant Description") rather than adding a dependency;
  handles the two date formats actually seen ("Jan 17, 2024" and
  year-only "1996" for old back issues). `POST /api/clz/import` (multipart
  file upload) fully replaces the stored snapshot every time - a CLZ
  export is always a complete dump, so "refresh" means replace, not merge.
  `GET /api/clz/status` and the upload control both live in a collapsed
  `<details>` on `pull-list.html` to stay out of the way day-to-day.
  **Matching is exact-normalized-title only, deliberately not fuzzy** -
  this session's own quick substring-match experiment (see the "18+
  months" CLZ discussion above) produced real false positives (`Batman`
  matching an unrelated 2019 `Archie Meets Batman 66` one-shot just from
  word overlap), so an unmatched pull-list title just shows no date
  rather than a wrong one.
  **Labeled "last purchased" everywhere in the UI, never "last
  shipped"** - this is purchase history, not publisher fact. A DCBS
  silently dropping a title from auto-cart (the exact failure this whole
  app exists to catch, confirmed repeatedly this session: Black Tower,
  Doom Patrol, Crowbound, Pathfinder Vampirella) looks identical in this
  data to a series that actually ended. It's meant as a signal for the
  user's own archiving judgment, never an auto-archive trigger.
  **`TitleNormalizer` relocated `.App` → `.Api`** (namespace
  `ComicReliefCoreApi.Api.Services`) so both layers can share the one
  normalization implementation - `.Api`'s CLZ import needs it now too,
  and `.Api` can't depend on `.App` (wrong direction). All callers
  (`PullListService`, `ComicsController`) updated to the new namespace.
  **Second occurrence of the EnsureCreated table-not-column gap:** a
  brand-new table needs the same hand-written-DDL treatment as a new
  column, just `CREATE TABLE IF NOT EXISTS` instead of a caught
  duplicate-column exception - SQLite handles "already exists" natively
  for table/index creation, no try/catch needed there.

- **DCBS `CurrentIssueText` tested live and ruled out as a "last shipped
  issue" source (8/31/2026)** — once a real DCBS session cookie was
  finally set on production, built `GET /api/pulllist/dcbs-search?term=`
  (read-only passthrough to `SearchSeriesAsync`, left in place as a
  harmless diagnostic/future preview tool) and tested it directly:
  - `Torpedo 1972` (one of the 6 titles archived this session as
    confirmed-complete) returned **zero search results** - not even a
    stale entry, it's just gone from DCBS's index.
  - `Batman` returned 17 series-code matches, but the actual flagship
    ongoing monthly series (code `136313`, unambiguously still shipping)
    came back with `currentIssueText: null` - identical in shape to how a
    dead series looks. Only entries with something solicited in the
    *current* catalog cycle (e.g. a tie-in mini's specific issue) had text.
  - `Vampirella` similarly only returned the specific issue currently
    up for order (`Vampirella (2026) #7 ... (AUG2670877)`), not a history.

  **Conclusion: `CurrentIssueText` reflects "what's solicited this
  catalog cycle," not a series' shipping history.** It goes blank for a
  healthy ongoing series between solicitations exactly as it does for a
  series that's permanently over - there's no way to tell the two apart
  from this field. Confirms the reasoning that led to building the CLZ
  import in the first place: DCBS is an ordering catalog with no concept
  of issue history, not a comics database. No DCBS-side alternative to
  the CLZ "last purchased" signal exists; don't re-investigate this
  without new information (e.g. a different DCBS endpoint surfacing).

## Explicit pull list — canonical source of truth

[`docs/pull-list.csv`](./pull-list.csv) is the definitive, persisted list of
every title the user wants tracked, merged from **all sources**:

- DCBS's own "sticky" pull list (titles that auto-carry month to month)
- DCBS's "unsticky" list (titles that don't persist and need re-adding
  each cycle)
- Titles that turned up in DCBS order history but weren't on either list
  (`Seen in orders only`)
- Titles listed on both sticky and unsticky under near-identical names,
  merged into one row (`Sticky + Unsticky (merged)`)

258 titles total. This file must not be treated as a one-off report —
unlike the monthly solicitation reports, it's foundational reference data
and should be edited in place going forward rather than regenerated from
scratch each session.

**Known gap:** this list was built from the first CLZ collection export.
A second, more complete CLZ export was provided afterward (more fields)
but this list has not been re-reconciled against it yet — worth doing
before treating it as fully authoritative.

**Validated against the actual 8/29/2026 final order:** every one of the
8 "Add — confirmed" items from `pull-list-matches-v3.html` (American
Caper, Black Tower, Crowbound, Cult-De-Sac, Denver, Doom Patrol, The
Rocketeer, World's Finest) was genuinely in the cart, and all 6 items the
report marked "stale/skip" (Avengers, Dune House Corrino, Arkham Horror,
Racer X, Speed Racer, Hyde Street) were correctly absent — good end-to-end
confirmation that the reconciliation methodology works.

**3 titles found in that order with no entry anywhere on the list —
added:**
- **You'll Never Leave This Place Alive** — new #1 debut (IDW, MR),
  open-ended with no announced issue count. Needs a check next month for
  whether DCBS carries it forward automatically.
- **Filthy Lambs** — new #1 (of 5) debut (IDW), a 5-issue limited series.
- **Vampirella vs Darkstalkers Special** — one-shot; probably doesn't need
  its own persistent entry since the Vampirella character fuzzy-pull rule
  already catches items like this (same pattern as Vampirella X
  Witchblade Special, below).

**Flagged rows needing action** (from the `Notes/Flags` column):

- *Checked and NOT solicited this month at all* (not just "missing from
  cart" — actually absent from the full August catalog): **Odin** and
  **Altered States: Warlords**. Likely finished or on hiatus — verify
  before assuming they'll return.
- *Series complete — prune or mark finished:* Lady Mechanika: The
  Mechanical Menagerie, Peril of the Brutal Dark, Solomon Kane: The Lion
  Errant, Spy Bunnies, The Cimmerian: Xuthal of the Dusk, Torpedo 1972,
  The Nice House by the Sea, and now also Denver (series finale shipped
  in this order).
- *Discontinued — remove:* W0rldtr33 (publisher cancelled it; DCBS issued
  a credit).
- *Never seen in orders — verify still wanted:* Sisterhood: A Hyde Street
  Story, Warhammer, John le Carré's The Circus, Deluge, Die!Namite (the
  ongoing, not the "Blood Red" one-shot which did ship). Pathfinder
  Vampirella no longer belongs in this bucket — its #1 debut shipped in
  the 8/29/2026 order.
- *One-time/incidental purchases — probably don't need a persistent
  entry:* Dynamite Dispatches, Ps Artbooks Magazine Psycho, Crisis
  Companion TP, Curses TP, Gatchaman TP, Devils Due Presents Lovebunny &
  Mr Hell, Vampirella X Witchblade Special, Vampirella vs Darkstalkers
  Special (both likely already covered by the Vampirella fuzzy-pull
  rule). Dark Horse Monthly Catalog is the one exception in this group —
  it's a recurring free catalog item ordered every month and probably
  *should* stay on the list.

A real implementation should turn "flagged rows needing action" into an
actual workflow (a review queue the user clears month to month) instead
of a static notes column.

## Prototyped, not yet real features

Everything below currently exists only as Python scripts + generated HTML
reports in a scratchpad, built fresh each session and sent as downloadable
files. None of it has a backend endpoint, a data store, or a schedule.

### 1. Master pull list reconciliation
Merge the user's DCBS "sticky" list, "unsticky" list (items that don't
persist across months and have to be re-added), and order history into one
master list, flagging titles that were ordered in consecutive prior months
but are missing from the current month's draft cart.

- Needs: persistent storage for sticky/unsticky/order-history data (today
  it's pasted/uploaded PDFs and CSVs, re-parsed each session), a merge step
  for titles that appear on both lists under near-identical names
  (`dual_listed` mapping today), and a "ordered N months running, absent
  this month" detector.

### 2. Pull-list-matches report ("solicited but missing from cart")
Cross-references the reconciled master pull list against the current
month's live DCBS solicitations, and flags each match as a genuine new
solicitation to add vs. a stale/relisted back issue (via DCBS's own
"Instock - Relisted" banner + expected ship date).

- **Known process gap (fixed twice, likely to recur):** the verified
  version of this report was built from a hand-typed list of title
  strings to check, rather than automatically running every flagged
  master-pull-list title against the live catalog. Two genuine misses
  (*The Rocketeer Infiltrator!* #4, *Batman/Superman: World's Finest* #56)
  were dropped this way and only caught because the user asked "haven't I
  been getting X?" A real implementation must not hand-curate this list —
  every flagged title from step 1 must be checked automatically.

### 3. New-issue-#1 tracker
Crawls every non-manga publisher category on DCBS for a given month and
surfaces every new series debut (`#1` or one-shot), grouped by series
across variant covers, with full solicitation text pulled from each
product page.

### 4. Fuzzy pull suggestions
Surfaces items *not* in the cart that match the user's known interests:
- **Favorite writers:** James Tynion IV, Garth Ennis, Cullen Bunn, Jeff
  Lemire, Joe R. Lansdale, Alan Moore. Determined empirically from the
  CLZ collection export. **Explicitly excludes DC/Marvel and any
  character/franchise-driven purchase** as evidence — the user buys those
  by character or team, not writer, so it would give false credit.
- **Favorite character:** Vampirella — any new Vampirella item not
  already in the cart, regardless of writer.
- **Favorite imprint:** Vertigo — any active Vertigo-imprint solicitation
  not already in the cart.
- **Favorite franchise/brand:** Warhammer — any new Warhammer-related
  title from any publisher, not already in the cart. Moved here from the
  pull list 8/31/2026: there's no ongoing "Warhammer" series currently
  solicited (hence its removal from `docs/pull-list.csv`), but the user
  wants to keep watching for new Warhammer-branded comics going forward
  rather than tracking one specific series.
- Today this matching is done by Claude reading solicitation text
  conversationally, not by a repeatable algorithm. A real implementation
  would need either a maintained writer/character/imprint ruleset applied
  programmatically, or an LLM-judge call (see below) with a fixed prompt
  per item.

### 5. Content notes
Per-title note surfaced only for titles that mention LGBTQ organizations
or themes/characters in their solicitation text, for the user's personal
content curation (stated reason: religious). Framed as a neutral
"content note," not a warning label, and requires confirmation from 2+
independent web sources before it's labeled "confirmed" (single-source
hits are labeled as such rather than asserted as fact).

- Needs: a real web-search step per flagged title (currently done
  manually per report), and a persistent decision on how many sources
  count as "confirmed" — 2+ was the standard set for this pass.

### 6. "Search for reviews of this comic book" link (stopgap)
Every card in the fuzzy-pulls/new-#1s report links to a Google search for
`"<exact title>" comic book review`, opened in a new tab.

- **Deferred real feature:** a dynamic prompt that fetches and summarizes
  actual review content on click. Not feasible as a static file — no
  place to hold an API key safely, and no live fetch from a downloaded
  HTML file. Would need either (a) a real backend endpoint that takes a
  title, searches, and summarizes server-side, or (b) publishing the
  report as a Claude Artifact with the "ask Claude" runtime capability
  instead of a static download.

## Report delivery format (applies to all of the above until they're real app features)
- Self-contained HTML, all cover images embedded as base64 data URIs —
  iOS's Quick Look previewer sandboxes local files and blocks remote
  image loads regardless of server-side hotlink permissions, so remote
  `<img src>` silently breaks in the Files app preview.
- Styled to match the app's western theme (parchment/leather/brass,
  price/notice badges, etc.) so a future real UI has a starting visual
  language.
- Built in scratchpad, copied into the repo only long enough to send via
  file delivery, then deleted — these are not meant to be committed
  artifacts.

## DCBS scraping gotchas (encode these into any real scraper)
- Category pages are `/products/<any-slug>/<numeric-id>` — the slug is
  cosmetic, only the numeric ID matters. IDs found via the homepage nav
  (9/2026): dc-comics=1, dark-horse=2, image-comics=3, marvel-comics=4,
  other=6, previews-catalog=34 (magazines/catalogs, not comics — small,
  ~29 items), trading-cards=10, boom-studios=36, idw-publishing=37,
  dynamite-entertainment=38, manga=42, scout-comics=46, vault-comics=47,
  titan-comics=48, archie-comics-publications=49, cinebook=50, drawn-
  quarterly=52, fantagraphics=53, oni-press=54, papercutz=55, udon-
  entertainment=56, viz-media-llc=57, yen-press=58, kodansha-comics=59,
  tokyopop=60, valiant-entertainment=61, seven-seas-entertainment=62,
  twomorrows-publishing=63, calendars=35, specials (no numeric id seen).
- Product pages are `/product/<code>/<any-slug>` — same deal, slug is
  ignored.
- Page size is controlled by a `ProductsPerPage` cookie. **Tested live
  9/2026 (not just read off the UI dropdown):** values well past the
  dropdown's documented 10/20/30/50/100 max are genuinely honored, not
  capped at 100 — `/products/dc-comics/1` returned 35/125/275/325 items
  for cookie values 10/100/250/500 respectively, and `/products/marvel-
  comics/4` returned 125/255 items for 100/500. Both plateaued once
  requesting past the category's actual current inventory (325 for DC,
  255 for Marvel at test time) — increasing the cookie further (1000,
  5000, 99999) returned the same plateaued count, not an error or a
  truncation at a rounder number. So there is no hard 100-item
  server-side cap; a real crawler can set this to something safely large
  (e.g. 1000+) and fetch each publisher category in one request instead
  of paginating.
- `/search/<term>` does full-text matching across titles, creators, *and*
  descriptions, not just titles — prone to false positives. It also
  renders an unrelated "featured items" carousel before the real results;
  the real results live inside `<ul class="thumblist">`. Any regex
  scoped to "first match on the page" instead of "first match inside
  `thumblist`" will silently grab the wrong item. Hit this bug twice.
- Full solicitation descriptions only exist on product pages
  (`<div class="detaildatacol"><p>...</p>`) — listing pages truncate.
- Relisted/back-issue status: `<div class="instock notice">` or
  `<div class="relist notice">` banner text plus an "Expected Ship Date"
  — a past date means genuinely stale, a future date is just
  informational (e.g. a real upcoming reprint).
- Writer field: `<li>Writer:</li>` on the product page. Price:
  `<li class="dcbsprice">DCBS Price: $X.XX</li>`.
- **No volume/series-generation field anywhere** — checked live 9/2026
  on both a current issue's product page and a facsimile reprint's,
  neither exposes anything like "Volume 3" or a generation number. This
  matters because DCBS's own pull-list matching doesn't distinguish a
  genuinely new issue from a same-month facsimile reprint of an old one
  (e.g. Batman #14 solicited alongside Batman #227 and #423 "Facsimile
  Edition" reprints, all three same month) — the only signal DCBS gives
  for this is the literal phrase "Facsimile Edition" in the title
  itself. Surfaced as `DcbsListingItem.IsFacsimileOrReprint`, computed
  at scrape time same as `IsRelisted`. Nearby text that looked like it
  might also signal a reprint but doesn't: "Anniversary" (e.g. "Kingdom
  Come 30th Anniversary" is a cover-variant theme on an otherwise
  perfectly current issue, not a reprint marker) and bare `(20XX)` year
  mentions (show up on ordinary current-year variant titles too) — both
  ruled out live against the full crawl before shipping this.
  **Second reprint marker found live 9/2026**: "Nth Ptg" (printing) -
  an additional print run of a still-selling issue, same problem as a
  facsimile (not the current volume's new issue) with different
  wording. Caught via a real user report: Crowbound #1 "2nd Ptg" was
  showing up as a pull-list match alongside the genuinely new Crowbound
  #2 the same month. `ReprintMarkerRegex` now catches both
  `facsimile edition` and `\bptg\b`; checked the full live crawl before
  shipping - 16 "Ptg" items found, all genuine reprints, no
  `reprint`/`reissue` wording found anywhere else worth also matching.
- Cover images: `https://media.dcbservice.com/{small|xlarge}/{CODE}.jpg`
  — no hotlink protection, but iOS Quick Look still needs them
  base64-embedded (see above).
- Series-name matching must normalize before comparing (strip
  punctuation, compare word sets) — a literal substring match on
  `"Dune House Corrino"` will never match the actual stored title
  `"Dune: House Corrino"` because of the colon. Caused one confirmed
  false "not in your collection" claim to the user.
- Pagination should stop when a page returns zero regex matches, not on
  a page-size heuristic (a "page has <90 items" guess was too fragile).
- A completed series doesn't always print "of N" in its cover-listing
  title — `Devil On My Shoulder` #4 never did, even though it was
  explicitly billed as a 4-issue mini and its final issue's own
  solicitation text said "Series finale!" outright. Detecting
  completion reliably needs to check the solicitation description, not
  just pattern-match the title.

### Page reorg: Solicitations tab retired the Comic Vine browse (9/2026)

The "Solicitations" nav tab (`index.html`) originally showed a Comic
Vine-backed monthly browse (prev/next month, "On Your List" badges) -
this session's own findings ruled Comic Vine out as a data source
entirely (stale/missing data for the actually-relevant month, wrong
issue numbers, coverage gaps - see the Comic Vine section above). User
feedback: "the full listings by publisher really belongs under the
solicitations tab. We haven't put anything there" - confirmed as a
full replacement (not a toggle/dual view) when asked directly, since
the tab wasn't seen as carrying real content anyway.

`index.html` now shows the full unfiltered by-publisher DCBS crawl
(same data as Candidates, via new `GET /api/solicitations/items` -
no pull-list cross-referencing, just everything). Candidates keeps
only the pull-list-matched view. Card-rendering logic
(`extractIssueIdentity`/`groupByIssue`/`issueCard`/`buildGroupCards`/
`renderByPublisher`/`filterByPublisher`) was pulled out to a shared
`solicitation-cards.js` rather than staying duplicated across both
pages' scripts. The splash screen (generic app-launch UX, never
Comic-Vine-specific) moved to its own `splash.js` with a
`window.dismissSplash()` hook the page's own loader calls.

Comic Vine's backend (`ComicVineService`, `/api/comics/upcoming`) was
deliberately left in place, unused - only `app.js` (now fully
superseded) was deleted. Revisit if the backend code itself should go
too.

**Also changed the same session**: facsimile/reprint editions are now
excluded from tracked pull-list matches entirely (see the
`IsFacsimileOrReprint` entry above) - a plain pull-list entry like
"Batman" means "the current ongoing series," not every historical
reprint DCBS resolicits the same month. They still appear in the full
by-publisher browse un-filtered, just not counted as a match. Also
added a `Cache-Control: no-cache` header to static file serving
(Program.cs) - this app is checked against its live deploy constantly
during development, and a browser (especially an iOS home-screen PWA)
silently serving a stale cached .js/.css file after a deploy had
already caused one "I don't see the change" report that turned out to
need a hard refresh to resolve.

### Order-sync: flag pull-list matches not in your order history (9/2026)

Real gap found via a real user check: the Candidates page could only
ever say "this matches your pull list and is currently solicited," not
"did you actually order it."

**First cut (superseded within the same session, see below): tracked
only the single most recent order.** Built after the user suspected
Altered States: Warlords #4 was a late addition their August order
predated - initially looked confirmed (the single-order check found it
missing), but turned out to be **wrong**: checking the real order page
directly (`GET /account/order/{id}` via the existing dcbs-raw
diagnostic) showed the exact opposite - the user's memory was right,
both new Amazing Spider-Man issues were already on the order. The
single-order design's real failure mode showed up next: DCBS
resolicited a *new cover variant* of Warlords #4 in a later cycle: the
single-order check correctly found it missing from the *latest* order
(true), but the user had actually already ordered a *different* cover
of the same issue on an *earlier* order - invisible to a check that
only ever remembers one order at a time. Result: a real duplicate
order, exactly what this feature exists to prevent.

**Fixed same session**: `DcbsOrderSnapshotLines` now accumulates every
synced order (`IDcbsOrderSnapshotStore.UpsertOrderAsync` replaces only
that one order's rows, scoped by `OrderId` - never a wholesale wipe),
and `GetProductCodesAsync` aggregates product codes across the entire
stored history, not one order. `IOrderSnapshotService.SyncRecentAsync`
fetches up to `maxOrders` (default 24, comfortably past this account's
entire ~20-order lifetime - confirmed live, `/account/orders` lists
the whole history on one page, no pagination to handle) via the
existing `GetRecentOrderIdsAsync`/`GetOrderLinesAsync` (both already
built for `PullListService`'s own purchase-lookup), fetching
concurrently but writing sequentially - same DbContext-concurrency
fix as `SolicitationService.RefreshAsync`, applied proactively this
time rather than re-hitting the bug. One button ("Sync Order History")
covers both the initial backfill and every future incremental sync -
re-running it is cheap and idempotent, existing orders just get
refreshed in place.

`SolicitationItem` gained `IsInLatestOrder` (name kept from the first
cut; means "in any synced order," not just the latest) - a cross-
reference, not a scraped fact, computed by case-insensitive product-
code matching (DCBS's order page uses uppercase codes, its listing
pages lowercase). The "not in order" check happens at the issue-group
level in the UI (any variant in the group counts as ordered), not per
exact product code - a user orders one cover of an issue, not every
variant DCBS solicits, so requiring an exact-variant match would flag
everything as missing. `POST /api/orders/sync-recent` and
`GET /api/orders/status`; UI lives on the Candidates page only (sync
button + status card, "Not in your last order" alert on affected
cards) - the full by-publisher browse (Solicitations tab) doesn't pass
`showOrderStatus` to `issueCard`, so this never displays there.

## Missed-issue continuity check (9/12/2026)
Automates a manual step in the user's own shipment-processing routine: a
running note of each ongoing title's next-expected issue, incremented on
receipt, investigated whenever a received issue skips ahead (real example
that prompted this: expecting Batman #23, receiving #24). `IIssueContinuityService`
(.App) cross-references the pull list against the full synced order
history (`IDcbsOrderSnapshotStore.GetAllLinesAsync`, added alongside this),
using `IssueNumberParser` (.Api) to pull the whole-number issue out of each
order line's title and `TitleNormalizer.IsLikelySeriesMatch` to attribute
it to a pull-list title. `GET /api/missed-issues` returns the flags; no UI
yet.

Deliberately whole-number issues only - a decimal issue ("#12.5") is an
interlude, not part of the normal numbering sequence, so `IssueNumberParser`
leaves it unparsed rather than truncating it to a misleading integer.

The one real design problem: telling a genuine gap apart from a
volume relaunch (issue number drops back to #1) using only order-line
titles, which carry no volume/series-generation field (confirmed absent
site-wide earlier this session). Resolved by walking each title's matched
issue numbers in chronological purchase order (DCBS order ids are
sequential, so ascending numeric order id works as a chronology - no
need to trust page position) and tracking a running `runMax`:
- next number is `runMax + 1` -> normal continuation.
- next number is `> runMax + 1` -> real gap, flag every number in between.
- next number is `runMax - 1` -> shipped out of order by one (e.g. #10
  arrives before #9); left alone, `runMax` doesn't move, so a real gap
  right after it still gets caught.
- next number is `< runMax - 1` -> treated as a relaunch, not a gap;
  `runMax` resets there with nothing flagged for the drop itself, but a
  gap _within_ the new volume still gets caught.

Verified against synthetic scenarios (not real order data - this needs a
merge to master before it can run against the live account) covering
each branch above, including the relaunch case correctly finding a gap
inside the new volume rather than either false-flagging the reboot or
going blind after it.

## Per-item shipment status (9/12/2026)
`GetOrderLinesAsync` now also scrapes each line's own Processing/Filled/Shipped/Cancelled
icon (DCBS's own "Shipment Status Legend" on every order detail page) as `DcbsOrderLine.Status`,
persisted on `DcbsOrderSnapshotLine` and fed into the missed-issue check (only `Shipped`
lines count as actually-received - a still-`Processing` or `Filled` line isn't in hand yet,
and a `Cancelled` one never will be).

Real finding while verifying this against the live account: an "order" here is DCBS's
monthly running preorder for that Diamond order-form cycle (product codes are literally
prefixed with it, e.g. "JUL26...") - not the same thing as a shipment. Its items don't all
ship that month - they ship whenever their own on-sale date and stock line up, sometimes
2-3 months later. So most `Processing` rows on a recent order are just "not due yet," not a backorder
problem - only `Processing`/`Filled` rows on an *old* order (should have shipped by now)
are a real signal. The user's actual received box (matching a DCBS "shipment", a different
entity - `/account/shipment/{id}`, no status icons at all since everything in it is by
definition already shipped) draws its items from whichever orders happen to be ready, not
from one single order.

Also replaced the order-line parser's old approach (three independent flat regex
match-lists zipped by position - title/code/status counts disagreed on the same real page:
40/40/38) with per-`<tr>` chunk parsing, so a field that's missing on one row (free items
like Comic Shop News/monthly catalogs don't get a pull-list-add form or a status icon) just
comes back null for that row instead of silently shifting every later row's fields out of
alignment. Known remaining gap: a row whose markup embeds its own nested `<tr>...</tr>`
before its real close is invisible to a plain non-greedy regex and gets dropped entirely
rather than misattributed (confirmed on one real order: 2 of 40 rows, both free items) - a
real HTML parser would be the actual fix if this is ever seen on a real series title.

## Box-shipment tracking: reading order by ship date (9/12/2026)
Automates the read-order half of the user's shipment-processing routine (see the missed-
issue-continuity section above for the other half). Deliberately skips the "upload the
packing list" step the user described - a shipment's own detail page
(`/account/shipment/{id}`, linked from `/account/shipments`) already has every line's title
and product code, the same information a physical packlist has, so `IDcbsClient` just scrapes
it directly (`GetRecentShipmentsAsync`/`GetShipmentLinesAsync`) the same way it already
scrapes orders. One real structural difference from an order's row markup, confirmed live:
a shipment row's `cartimg alt` holds the long creators/description blurb, not the title - the
real title is the plain text immediately before the `productcode` div instead, so this needed
its own `ShipmentRowTitleRegex` rather than reusing the order parser's title regex.

`IShipmentTrackingService.GetReadingOrderAsync` cross-references each line's issue number
(`IssueNumberParser`) and title (`TitleNormalizer.IsLikelySeriesMatch`) against a new
per-issue CLZ table (`ClzIssueRelease` - the existing `ClzSeriesSummary` throws away
per-issue dates by aggregating to one row per series, so this needed a parallel table
populated from the same CSV upload) to group items by release date. No interest ranking -
the user was explicit that this doesn't belong in the app, since it's a personal judgment
call made fresh each shipment, not something to derive from data.

Missed-issue detection deliberately reuses the existing order-based Shipped-status
pipeline rather than building a parallel implementation for shipments - a shipment's items
are definitionally already `Shipped` on whatever order they came from, so re-running
`/api/orders/sync-recent` then `/api/missed-issues` already covers "check what was
received" without this feature needing its own copy of that logic.

Verified against the user's real shipment #1244667 (51 items) and CLZ export: 33 of the
37 items with a real issue number matched to the correct CLZ release date, zero wrong
matches. The 4 misses are a genuine gap in `IsLikelySeriesMatch`, not a bug in this
feature: CLZ's series name for "Batman/Superman: World's Finest" hits the apostrophe
inconsistency already documented on `TitleNormalizer` ("World's" vs DCBS's own "Worlds"
becomes "world s" vs "worlds" once the word-boundary normalizer turns the apostrophe into
a space instead of dropping it); "X-Men '97" and "Madame Tarantula" both have an extra
descriptive word between series and issue number that only DCBS's title carries ("Season
Two", "Magazine") which `IsLikelySeriesMatch` requires to be the issue number itself.
Loosening that requirement to allow one extra word would reintroduce the exact false-positive
class it was built to prevent (e.g. "Batman Beyond #1" wrongly matching a plain "Batman"
entry), so this is left as an accepted false negative - the item just lands in an "unknown
date" group instead of a wrong one. Also expected and correct: Comic Shop News, DC Connect,
the monthly catalogs, and Psycho #2 all land in "unknown" too, since none of them were ever
scanned into CLZ with a real per-issue date to match.

## Open questions for a real implementation
- Where does pull-list/order-history/CLZ data live persistently, and how
  does it get updated (re-upload each month vs. an integration)?
- Does fuzzy-pull matching become a fixed rule engine, or a per-item LLM
  judge call (Haiku 4.5 via the Claude API) — and if the latter, what's
  the cost/latency budget for a ~2000-item monthly crawl?
- Does this surface inside the PWA itself (requires a backend + scheduled
  scrape job) or stay a periodically-generated report?
- Reviews feature: static search link (current stopgap) vs. real
  summarization via a backend endpoint or an Artifact with Claude access?

## Real incident: shipment-scoped CLZ upload wiped the full collection snapshot (9/12/2026)
Same day the per-issue CLZ table shipped, the user uploaded a shipment-scoped CLZ export
(just the ~40 issues in one box) through the existing `/api/clz/import` endpoint - the only
CLZ upload path that existed. Both a full collection export and a shipment-scoped export
have the same CSV shape (Series/Issue/Release Date columns), so it parsed "successfully,"
but `ImportAsync` wholesale-replaces the stored snapshot (`ClzSeriesSummaries` via
`ReplaceAllAsync`, and until this fix `ClzIssueReleases` the same way) - collapsing the
account's whole collection down to that shipment's ~37 series. Confirmed live via
`/api/clz/status` right after: `seriesCount` dropped to 37.

Root cause was mine: the new per-issue feature reused the existing full-replace upload path
without separating the two upload use cases it now has to serve - an occasional full
snapshot vs. frequent shipment-scoped additions. Fixed by:
- `ClzIssueReleases` switched to upsert-by-(NormalizedSeries, IssueNumber) merge semantics
  (`IClzImportStore.UpsertIssuesAsync`) - safe to call from either a full or shipment-scoped
  export, since it only ever adds/updates, never deletes.
- `ClzSeriesSummaries` keeps its wholesale-replace semantics (that's the correct behavior
  for a genuine full export), but it's now only reachable from `ImportAsync` / the
  "Upload full collection" button - a new, separate `ImportShipmentIssuesAsync` /
  `POST /api/clz/import-shipment-issues` / "Upload shipment export" button never touches it.
- pull-list.html's upload section now explicitly warns which button does the destructive
  wholesale replace, rather than one unlabeled "Upload" button serving both cases silently.

Remediation for the account itself: the user needs to re-upload their real full CLZ
collection export once via the (now correctly labeled) full-collection button to restore
what got wiped - this fix prevents a repeat, it doesn't undo the one that already happened.

## Follow-on bug from the fix above: duplicate-cover crash (9/12/2026, same day)
Restoring the full collection export (3644 rows) via the newly-fixed full-import endpoint
crashed with a 500 on the very next upload attempt. Root cause: this account genuinely owns
multiple covers of some issues (confirmed real earlier this session with two different owned
"Vampirella #6" covers) - `ParsePerIssueRows` produced one row per *owned copy*, not per
issue, so two covers of the same issue produced two rows with the identical
(NormalizedSeries, IssueNumber) key. The first full-import call succeeded (nothing read that
key set back yet), silently inserting the duplicates; the *next* upsert call's
`existing.ToDictionary(...)` then threw `ArgumentException` on the duplicate key it had
itself created, which the controller didn't catch (only `InvalidDataException` was handled),
surfacing as an unhandled 500 - after the series aggregate had already committed its own
replace, which is why the UI showed an updated series count and timestamp alongside a
failed-upload message.

Fixed at the source: `ParsePerIssueRows` now dedupes by (NormalizedSeries, IssueNumber)
during parsing - the release date is a fact about the issue, not about which cover is
sitting in the collection, so multiple owned covers collapse to one row. `UpsertIssuesAsync`
also switched its dictionary build to `GroupBy(...).First()` instead of a plain
`ToDictionary`, so it degrades gracefully instead of throwing if duplicate-keyed rows are
ever present regardless of how they got there. Startup migrations added a one-time cleanup
(`DELETE ... WHERE Id NOT IN (SELECT MIN(Id) ... GROUP BY ...)`) to remove the duplicates
this incident already wrote into the live table.

## Timestamps displaying in UTC instead of local (9/12/2026)
Every "imported"/"synced"/"refreshed" timestamp across the app was silently showing UTC
wall-clock time in a browser that was already correctly calling `.toLocaleString()` on it.
Root cause: SQLite has no timezone-aware datetime type, so EF Core reads every `DateTime`
back with `Kind=Unspecified` regardless of what was written. System.Text.Json serializes an
`Unspecified`-kind `DateTime` without a trailing "Z"/offset, and a browser's `new Date(...)`
treats an offset-less ISO string as already being in the *local* time zone rather than UTC -
so the UTC number got displayed unconverted instead of shifted to local time. Every
`DateTime` in this app is `DateTime.UtcNow` by convention, so this affected every one of
them, not just the CLZ import timestamp that surfaced it.

Fixed once, globally, in `ComicReliefDbContext.OnModelCreating` - a value converter applied
to every `DateTime`/`DateTime?` property across every entity forces `Kind=Utc` back on read
(a no-op on write), rather than patching each JS call site or each individual DTO. `DateOnly`
fields (ReleaseDate, ShippedAt, etc.) were never affected - no time component, no ambiguity.

## Shipments tab (9/12/2026)
The shipment-tracking backend (reading order by ship date, missed-issue check) shipped
earlier today with no real UI - just a CLZ upload control bolted onto the Pull List page,
which the user correctly called out as the wrong home for it. Added a real `Shipments` tab
(`shipments.html`/`shipments.js`) between Candidates and DCBS Session in the shared nav:
lists recent shipments straight from DCBS (`GET /api/shipments`, no packing-list upload
needed - see the box-shipment-tracking section above for why), lets the user upload that
shipment's own CLZ export inline, shows the reading order grouped by release date, and
carries a "Sync Order History & Check" action that reuses the existing
`/api/orders/sync-recent` + `/api/missed-issues` endpoints - one screen matching the user's
actual physical workflow (pick the shipment, get release dates, read in order, check for
gaps) instead of scattering its pieces across pages built for a different purpose. Moved the
shipment-scoped CLZ upload off pull-list.html entirely, which now only carries the full-
collection upload (with a pointer to the new tab for the other case).

## Fixing the shipment-reading-order matching gaps for real (9/16/2026)
Revisited the 4 "unknown date" false negatives documented earlier this session (Batman/
Superman: World's Finest, Madame Tarantula, both X-Men '97 issues) after the user correctly
pushed back that a web search wasn't the right tool - the ship dates already existed in
their own CLZ export, this was purely a title-matching precision problem. Root-caused each:

- **Apostrophe drop** (World's Finest): CLZ keeps the possessive ("World's" -> naively
  "world s", two tokens once the word-boundary normalizer turns the apostrophe into a
  space), DCBS's own title drops the letter entirely ("Worlds", one token) - the two can
  never line up as written. Fixed in `TitleNormalizer.NormalizeKeepingWordBoundaries`:
  apostrophes are now removed outright (not turned into a space) before the general
  punctuation pass, merging "world's" into "worlds" to match DCBS's own convention. General
  fix, benefits every caller (pull-list/solicitation matching too), no new false-positive
  risk - removing a character only makes two tokens match more, never less specifically.
- **Extra subtitle word** (X-Men '97 "Season Two", Madame Tarantula "Magazine"): DCBS's
  title carries a subtitle CLZ's series name doesn't record, sitting between the series name
  and the issue number that `IsLikelySeriesMatch` required to be immediate. Fixed with a new
  optional `maxGapWords` parameter (default 0 - every existing caller's behavior is
  unchanged) that allows up to N words in the gap. Deliberately NOT loosened for pull-list/
  solicitation matching itself (an open-ended "does this title belong to any tracked
  series" check, where a false positive silently mistracks a series - a real past incident
  with "Archie Meets Batman 66" vs a bare "Batman" entry) - only `ShipmentTrackingService`
  passes `maxGapWords: 2`, since it independently double-checks the exact issue number
  against one specific known CLZ row rather than just "some digit follows," and a wrong
  match there only affects a display grouping, not what a title gets tracked as.

Re-verified against the same real shipment (#1244667) and CLZ export used earlier: all 4
previously-missing items now match their correct release date, and the "unknown" group
dropped to exactly the 14 items with no real CLZ per-issue date to match (catalogs, Comic
Shop News, and the two TPs/reprint already known to lack one) - 37 of 37 real issue-numbered
items now match correctly, zero wrong matches.

## Manual ship-date override (9/16/2026)
A small number of items will never get a clean release date from a CLZ upload - either CLZ
has no catalog record at all (Lovebunny & Mr. Hell, a small-press one-shot fulfilled outside
normal Diamond/Lunar distribution) or the only date on file is unhelpful (Psycho #2, a PS
Artbooks reprint whose CLZ record carries the *original* 1971 printing's date, not this
2026 reissue's). Decided against automating a web lookup for these - it happened once in
this account's real history, and building a reliable search-and-parse pipeline for
something this rare isn't worth the ongoing complexity (see conversation). Instead added
`POST /api/clz/issue-release` (`IClzImportStore.SetIssueReleaseDateAsync`) to set or correct
one issue's date directly, and a small form for it on the Shipments tab. The `series` value
has to read as a prefix of the *DCBS* line's own title up to the issue number, not
necessarily CLZ's own series field - both Lovebunny and Psycho's real DCBS titles carry a
publisher/imprint preamble ("Devils Due Presents...", "Ps Artbooks Magazine...") that CLZ's
series name omits, so CLZ's own value wouldn't have matched the shipment line either way.

## Reading Log (9/16/2026)
Automates the last piece of the user's own manual guard-rail process: recording which issue
of which series they just read, so they don't lose their place or accidentally read out of
release order while working through a long backlog (reading multiple same-universe series
in strict release-date order for continuity, and separately reading new standalone 2026
series each in their own release order).

Deliberately a flat log, not a modeled set of separate "reading threads" (one per
continuity/series) - the user confirmed this explicitly when asked, since which thread
something belongs to is a judgment call they make themselves, not something worth the app
encoding. `ReadIssue` (new table) just records (Series, NormalizedSeries, IssueNumber,
ReadAt) - ReadAt is nullable because the user's own already-recorded reading history has no
real per-entry dates, only the order read; backfilling those with fabricated dates would be
dishonest, so insertion order (auto-increment Id) is the source of truth for ordering
instead, and every row logged from now on is naturally inserted after all of them regardless
of whether it also gets a real timestamp.

Reuses existing infrastructure rather than building parallel lookups: "search issues I own"
is a new permissive substring search over `ClzIssueRelease` (`IClzImportStore.SearchBySeriesAsync`
- deliberately not `IsLikelySeriesMatch`'s strict rules, since a human visually confirms the
result here rather than an automated cross-reference risking a wrong match), and "what else
shipped the same week" is an exact-date lookup against the same table
(`GetIssuesByReleaseDateAsync`) - DCBS's own release-date granularity already buckets by
weekly ship day, so exact-date equality already means "same week." `IReadingLogService`
composes both. New `ReadingLogController`: `GET /api/reading-log/search-owned`,
`POST /api/reading-log/read`, `POST /api/reading-log/backfill` (one-time import, no dates),
`GET /api/reading-log/same-week`, `GET /api/reading-log/recent`. New `Reading Log` tab
(`reading-log.html`/`.js`) between Shipments and DCBS Session: search box, mark-read buttons,
a same-week list once something's marked read, and a recent-reads list.

### Backfill, and a real correction (9/16/2026)
Backfilled 261 issues from the user's own separately-kept reading history, cross-referencing
every title against the live CLZ data first (see conversation) rather than trusting the
user's shorthand titles/volumes blindly - resolved real ambiguities this way (three
different "Alien" volumes matched by which one's total issue count exactly matched the
given range; a duplicate "Blue Book" / "Blue Book: 1947" entry resolved by which one's dates
came first; an "Action Comics Annual 2023" with no book actually labeled that resolved by
finding the one annual whose real release date fell inside the surrounding reading window).

One entry ("Spider-Man: End of the Spider-Verse") had no CLZ record under any spelling
tried, including via a live DCBS series search - backfilled blind under DCBS's real series
name ("Spider-Verse") with no release date, the correct call at the time given the
information available. The user later identified the real source: a plain "Spider-Man, Vol.
4" (not "Amazing Spider-Man") that a query for "Spider-Man, Vol" would have surfaced
immediately - it just hadn't been tried, since "Spider-Verse" being a real, independently-
confirmed DCBS series name looked like enough evidence to stop looking. Correcting it
exposed a real gap: there was no way to fix a mis-attributed entry other than living with it
or truncating the whole table. Added `IReadIssueStore.DeleteAsync` /
`DELETE /api/reading-log/read` (by series + issue number) - a small addition, but the
backfill process just demonstrated it's not a hypothetical need.

### Reading log type-ahead suggestions (9/16/2026)
`GET /api/reading-log/suggest`: type a few letters of a series and see one row per matching
series (not one row per issue, unlike `search-owned`) annotated with the lowest-numbered
owned issue not yet logged read - the actual next thing to read for that book, or "Caught
up" if every owned issue is already read. `IReadingLogService.SuggestSeriesAsync` groups
`SearchBySeriesAsync` results by `NormalizedSeries` and picks the min unread issue number per
group. `reading-log.js` debounces the search box's input event (200ms) and renders results in
a dropdown under the box; clicking a suggestion fills the box and runs the normal full search.

### Auto-tracking new #1s from order history (9/17/2026)
Real gap this closes: "You'll Never Leave This Place Alive" #1 was ordered 8/29/2026 but
never explicitly run through `AddToPullListAsync`, so it sat as "seen in orders only, not on
either list" in `docs/pull-list.csv` until the user noticed by hand while checking on issue
#2's solicitation. There was no automation watching order history for a series being ordered
for the first time.

`IPullListService.DetectAndTrackNewFirstIssuesAsync` now runs automatically at the end of
every `IOrderSnapshotService.SyncRecentAsync` (both `candidates.html`'s and `shipments.html`'s
"Sync Order History" buttons already call this). It scans every synced order line
(`IDcbsOrderSnapshotStore.GetAllLinesAsync`, skipping Cancelled lines - never actually kept)
for one with issue number 1 (`IssueNumberParser.TryParseWholeIssueNumber`) whose series title
(new `IssueNumberParser.TryExtractSeriesTitle` - everything before the "#1" match) doesn't
already match a tracked `PullListEntry`. Anything new is run straight through the existing
`AddToPullListAsync` - sticky first (DCBS search-and-add, then the order-form route), falling
back to marking it Unsticky with a reason if neither sticks - exactly the two-tier behavior
the user asked for, and already what that method did for a manually-triggered add.

A detected title whose extracted series name contains "One-Shot" or "Special" as its own
word is left `Unresolved` instead of auto-added, matching the existing manual convention in
`pull-list.csv` of not persistently tracking real one-shots (e.g. "Vampirella X Witchblade
Special", "Vampirella vs Darkstalkers Special" - both flagged this way in a scratch
verification run) since there's no next issue to keep pulling. Real annuals ("Batman
Annual", "Star Wars Poe Dameron Annual") are deliberately not caught by this filter and do
get auto-tracked, matching those already being persistent Sticky entries in `pull-list.csv`.

**Known, accepted limitation:** this is a title-text heuristic, not a real format signal -
DCBS's order lines carry no explicit single-issue/one-shot/TP flag. A one-shot with no
textual cue in its title doesn't get caught: "Devils Due Presents Lovebunny & Mr Hell" (a
real one-shot already on file, per `pull-list.csv`) verified in the same scratch run as
*not* triggering the one-shot filter, and would be auto-tracked as if it were an ongoing
series. The fix once that's noticed is archiving the resulting entry (`SetArchivedAsync`,
already existed) rather than chasing a perfect heuristic - cheaper, and consistent with how
the rest of this matching logic already accepts known false negatives/positives over
guessing wrong silently.

Every line this method evaluates - auto-tracked, marked Unsticky, or skipped as a likely
one-shot - gets a `PullListEntry` row either way, so a title is only ever evaluated once
across repeated syncs rather than re-flagged forever. `OrderSyncResult` gained a
`NewFirstIssues` list surfaced in both calling pages: `shipments.html` gets a full "Newly
tracked from orders" section, `candidates.html` folds the count into its existing sync
status message.

## Real finding: DCBS's "Pull List Matches" table includes titles NOT on the sticky pull list (10/10/2026)

**Corrects an assumption stated as fact in `docs/ORDERING-PROCESS.md`** (added 10/9, same
session): that DCBS's "Create Order from Pull List" page builds its "Pull List Matches"
table purely by cross-referencing solicitations against the account's real, persistent
sticky pull list (`/account/pulllist`). That's wrong, or at least incomplete.

Confirmed by comparing two real printed pages from the same account, same month
(September 2026 preorders):
- The "Create Order from Pull List" page's "Pull List Matches" table (Qty to Add
  pre-set to 1) included **Death Vigil (2026) #4**, **Monstress #66**, **That Texas Blood
  Hell Comes To Allison Ranch #3**, and **Die Loaded #11**.
- The real `/account/pulllist` page's "Current Pull List Titles" list - the actual sticky
  list, alphabetized, confirmed complete (runs start to finish, ends in the site nav, no
  pagination) - has **none of those four series** anywhere in it. Verified by exact
  series-name grep against the full extracted list, not a fuzzy guess.

So matching onto the order-build page's "Pull List Matches" table is not proof a title is
genuinely on the sticky list - DCBS's matching there is evidently broader than just that
list. The order-build page's own copy hints at why: the `/account/pulllist` page explicitly
offers two separate ways to get a title into pull-list territory - "Search for Pull List
Titles" (the real sticky add) and "add items directly from your order history" - suggesting
the order-build page's candidate list may draw on order history too, not only the sticky
list. Unconfirmed which mechanism actually explains it; DCBS gives no way to ask it directly.

Checked the obvious alternative explanation first and ruled it out: this app's own order
sync (`/api/orders/search`) also shows **zero** prior orders for all four titles - but that
window only covers the last 21 synced orders (~7 months back), so it can't rule out an order
from further back explaining DCBS's own, unknown-length lookback.

**Practical takeaway, until DCBS's real logic is understood:** a title showing up in "Pull
List Matches" is not by itself a reason to assume it's wanted - cross-check it against
the real `/account/pulllist` page (or run `/api/pulllist/reconcile`, which pulls in anything
genuinely sticky but untracked by this app) before assuming "on my pull list" rather than
"DCBS thinks I might want this."

## Reading order picked the wrong CLZ volume (11/15/2026)
CLZ records volumes separately ("Batman, Vol. 3" #14 from 2017, "Batman, Vol. 4" #14 from
2026); DCBS titles are undecorated ("Batman #14"), and `ShipmentTrackingService` strips
", Vol. N" from CLZ names to match them - so every volume matched and the first row won.
Confirmed live: 112 books across all 19 boxes sorted to 2014-2024 dates (Batman, Superman,
Amazing Spider-Man, Vampirella, Star Wars, Twilight Zone...), bunching at the top of each
box. `GetReadingOrderAsync` now takes the box's ship date (passed by the Shipments tab,
looked up from `/account/shipments` otherwise), keeps only the most specific matching
series names, then picks the latest release date no more than 14 days past the ship date
(DCBS can ship a few days ahead of CLZ's listed date). Verified by diffing every box before
and after. Still wrong, all title-shape quirks rather than volume collisions - use the
manual date form on the Shipments tab: "Amazing Spider-Man Annual #1" and the "Amazing
Spider-Man 1000/Queen In Black" bundle (both read as ASM #1), and "Batman Superman Worlds
Finest 2026 Annual #1" (reads as Worlds Finest #1; CLZ puts "Annual" before the year).

## Cart Check flagged a relaunched series' earlier volume (11/15/2026)
Vampirella relaunched at #1 in February 2026; Cart Check flagged "Vampirella (2026) #10"
(November) and "#9" (October - the user removed it from that cart on this advice, though it
ended up on the order anyway) as duplicates of the 2025 run's #10/#9. DCBS's "(2026)" tag
can't be trusted to separate volumes - the same 2026 run also appears as plain "Vampirella
#6". Numbered issues now only match orders from the series' current run (after its last
drop back to #1/#2, by order id), series names must match exactly apart from a trailing
year (the old word-prefix rule would also pair "Vampirella" with "Vampirella Paradise"),
and cancelled lines no longer count. Verified live against the November cart (27/27 clean)
plus the October order's real duplicates (all still flagged).

## Reading Log: a series' first read issue is its starting point (11/21/2026)

Problem: "Next" was the lowest owned unread issue, so a series the user started logging
mid-run (e.g. Detective Comics Vol. 3 at #1068) kept pointing back at its oldest issue
until everything earlier was backfilled - which we did once by hand (#934-#1067, undated, so
they stay out of Recently read), but shouldn't need to for every series. Once this shipped,
the user had that backfill undone (all 134 rows deleted; none had been read before it), so
Vol. 3 now starts at #1068 and the older issues are simply unread-and-folded-away.

Decision (user-approved): per series, the lowest issue marked read is where logging started.
- **Next** = first owned unread issue after the highest read one (lowest owned if none read).
- **Skipped** = owned unread issues strictly between the lowest and highest read issue. These
  are real skips (they happened while logging) and are shown: "Next: #1085 · 1 skipped (#1083)",
  and flagged on the issue row in search results.
- Issues before the starting point are *not* marked read and not flagged - any skip there
  predates the log and can't be known. In search results they, along with already-read issues
  before the latest one, fold behind a "Show N earlier issues" checkbox.
- Marking an earlier issue read moves the starting point back on its own (it's just the min).

## Expired DCBS session made order sync "succeed" silently (11/21/2026)

The user synced order history and got "Synced 23 orders", but "last synced" stayed at
11/16 and New Since Order said "No synced order to compare against yet". The cause was the
stored DCBS cookie (last updated 9/19) being expired. Solicitations still refresh, because
publisher preorder pages are public. `/account/orders` returned the login page, so there
were zero order ids, nothing was fetched, and the sync reported the *stored* order count as
if it were fresh. `most-recent-date` got the same login page and returned null.

Fixes:
- `SyncRecentAsync` now throws `DcbsSessionExpiredException` when it finds zero order ids
  and `IsSessionValidAsync` is false. The controller turns that into a 409 with a
  "refresh the cookie on the DCBS Session tab" message, which the Solicitations, Candidates
  and Shipments sync buttons all show.
- `GetMostRecentOrderDateAsync` falls back to the newest synced order date (`OrderDate` on
  the snapshot lines) when the live lookup fails or comes back empty.

Also: the tab labels looked blurred on iPhone because they sat in iOS's soft-blur band just
below the status bar. The nav now adds up to 14px of extra top padding, only when a
safe-area inset exists.

## Reading Log is now the launch tab (11/30/2026)
The user asked for the Reading Log to show after the splash instead of Solicitations. `/`
(the manifest's start_url) now serves `reading-log.html` via `DefaultFilesOptions` in
Program.cs, rather than changing start_url, because an installed iOS home-screen app keeps the
start_url it was installed with. The splash markup and `splash.js` moved from `index.html` to
`reading-log.html`, and `reading-log.js` dismisses it once Recently read loads. Solicitations
is unchanged at `/index.html`, which every nav bar links to explicitly.

## Cards mention any earlier purchase, not just regulars (12/13/2026)
Hide Nor Hair #2 sat on Candidates with no purchase line, even though #1 was in order 991536.
That happened because RegularPurchase was only set for series ordered in at least 2 of the
last 6 order months. The user pointed out that the minimum hides useful information: a
one-shot never comes back, and for a series, knowing you bought an earlier issue is the whole
point. `BuildRegularPurchases` now returns every series in the order history (all of it, not
just the window), with MonthsBought possibly 1 or 0. Cards say "↻ You buy this" at 2+ months
and "↻ You've bought this" otherwise, and leave the months count out when it's 0. The
Regulars view keeps its 2-month filter client-side (`REGULAR_MIN_MONTHS`), so it's still only
the series you buy regularly.

## Cart Check from an iPhone Shortcut (12/14/2026)
Pasting a cart PDF into Cart Check (added 12/13) doesn't work on iPhone. iOS Safari doesn't
expose a PDF on the clipboard to a web page: `navigator.clipboard.read()` reported no types at
all, and long-press Paste in the text box didn't work either. That feature has been removed.

What replaced it is a "Check DCBS Cart" iPhone Shortcut on the Share Sheet. It takes a PDF and
POSTs it as form field `file` to `/api/orders/check-cart-pdf`, which already saves the cart as
the checked cart. Then it opens `/cart-check.html?last=1`. New `GET /api/orders/checked-cart`
(`RecheckSavedCartAsync`) re-runs the duplicate check on the saved cart, without re-saving it,
and returns it with its CheckedAt. The page shows that time, so a failed upload can't pass off
an older cart as the new one.

The Shortcut as actually built sends "Request Body: File", which is the raw PDF as the body
rather than a form field. `check-cart-pdf` now reads the request by hand and accepts either a
multipart `file` field or a raw body.

First real Shortcut run (12/14/2026): nothing arrived, so the saved cart stayed the 11/15 one,
and the page said nothing either, probably because the opened URL lacked `?last=1`. Cart Check
now always shows a status card with the last checked cart's time and counts. The newest upload
attempt (in-memory `CartUploadLog`: time, content type, size, error) is included in
`GET checked-cart`, and a failure newer than the saved cart turns the card red with what was
received. `?last=1` still renders the full results, and only when the newest upload didn't fail.

## Cart Check reads screenshots by OCR (12/14/2026)
The Shortcut only worked from a PDF saved to Files, which defeats its purpose. The screenshot
editor shares a picture. `check-cart-pdf` now takes PNG, JPEG and HEIC pictures, plus PDFs with
no text layer: a PDF whose text parse finds nothing falls back to OCR (`CheckCartFileAsync`).

How it works:
- `CartImageReader` shells out to command-line tools installed in the Docker runtime stage:
  `heif-convert` for HEIC, then netpbm for grayscale and invert (the cart is light text on
  navy), then `tesseract --psm 11`. PDFs go through `pdftoppm -gray` first.
- ImageSharp was rejected: 3.1.x has open advisories, and 3.2 needs a license key at build time.
- The picture is OCR'd in 2400px strips with 200px overlap, because Fly has 256MB. A whole
  full-page capture in color peaked at 233MB; a strip peaks at about 50MB. Each word is kept by
  the strip that owns its middle, and reading stops at "Cart Total:".
- `DcbsCartImageParser` places the columns from the Title/Price/Quantity/Total header. With no
  header (a screenshot scrolled past it), it uses the "Remove from cart" links and the two
  dollar-amount columns instead. Rows end at each "Remove from cart" line.
- Quantity = Total / Price, because the white quantity box mostly doesn't OCR. If neither
  amount reads, it assumes 1 and says so.
- `ConfirmScannedItemsAsync` checks each code against the solicitation list: exact match,
  else the unique code within edit distance 2, else a unique normalized title. A match swaps in
  DCBS's own title and code. No match keeps the OCR text with a warning.
- Warnings are stored in the new `CheckedCartLines.Warning` column (hand-written ALTER TABLE),
  so they survive to the `?last=1` page the Shortcut opens.

Measured on the real December cart (1320x13080 full-page capture, 19 items): PNG, JPEG, HEIC
and picture-only PDF each read all 19 items in 2.5-4s, and every code matched a solicitation.
The PNG also got all 19 prices and quantities; JPEG and picture-PDF lost a few quantities to
the assumed-1 note. Two OCR failures shaped the design:
- Tesseract's default page layout (psm 3) merged a title line with the price box beside it,
  garbling "$3.09" into "83.08". Sparse-text mode (psm 11) fixed that.
- In one strip, psm 3 lost a whole "Remove" word, merging two items. The parser now also accepts
  "from cart" as a row end, and splits a row that still holds two codes at the first code.

Single-screen screenshots read correctly but only check the items visible, and still replace
the saved checked cart.

First live run (12/14/2026, same December cart): the PNG read all 19 items correctly but took
27s on the shared CPU. A full-page HEIC then OOM-killed the 256MB machine with a 502. Measured
locally: `heif-convert` to PNG peaked at 139MB and `pngtopnm` at 52MB, on top of the .NET
process (105MB idle, up to 170MB). Fixes:
- HEIC now decodes to JPEG, which peaks at 90MB, and `jpegtopnm` streams at about 2MB.
- Only one OCR read runs at a time (semaphore).
- Workstation GC with `GCConserveMemory`.
- `swap_size_mb = 512` in fly.toml, so a spike slows down instead of killing the machine.

The combined peak is still about 200-230MB. If OCR uploads keep straining memory, the real fix
is a 512MB VM, which is a cost decision for the user.


## Cards said "Not ordered yet" for a late variant of an already-ordered issue (12/14/2026)
The user asked why Odin #7 and Vampirella (2026) #5 were on Candidates as "Not ordered yet".
Odin #7 Cvr A was ordered 11/16 (NOV2670392), and the December catalog lists only a Cvr D
"Dorc Team-Up" variant. Vampirella (2026) #5 Cvr C was ordered in June, and the December list
has a relisted $56 Dynamite.com-exclusive bundle of it. The cards' Ordered line matched only
exact product codes of the covers in the *current* solicitations, and the originally ordered
covers came from earlier catalogs, so nothing matched.

Fix: the Cart Check rule (same series + exact issue number within the series' current run,
with relaunch detection, cancelled lines excluded) moved into `OrderedIssueIndex`. It is now
shared by Cart Check and `SolicitationService`, so `IsInLatestOrder` is also true when another
cover of the same issue was ordered. Facsimile/reprint listings still need an exact code.
Such late variants now drop out of Candidates, which hides already-ordered issues.

## No iPhone-only way to get a DCBS cookie (12/16/2026)
The cookie expired again, and the user asked how to get one on iPhone. `dcbs-session.html`
promised iPhone steps in this file, but they never existed; the page now gives the real
desktop steps and says plainly that Safari alone can't do it.

Why the app can't log in itself: `/account/login` posts UserName/Password/RememberMe plus an
anti-forgery token, but the form carries a **Cloudflare Turnstile** captcha
(`cf-turnstile`), so a server-side login would need a human to solve it in a real browser.
The auth cookie (`.ASPXAUTH`, ASP.NET forms auth) is presumably HttpOnly, as is the
`__RequestVerificationToken` cookie seen live, so a bookmarklet reading `document.cookie`
can't get it either. Ticking "Remember me" at login should give a longer-lived ticket. The
9/19 cookie lasted until about 11/21.

