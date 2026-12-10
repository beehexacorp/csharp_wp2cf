# wp2cf (C# edition)

`wp2cf` stands for WP (WordPress) to CF (Cloudflare).

Migrate a public WordPress site to static HTML on Cloudflare Workers. wp2cf keeps the original URL paths and theme assets, checks coverage against the old site, and compares the result visually in a browser.

**Status — early (0.1.1).** On the parity tests below, this port writes byte-identical `content/`, `public/` and `dist/` to the PHP edition (php_wp2cf 0.1.3). Coverage is measured against discovered URLs, not against every URL WordPress could serve. Verify a real site before any cutover.

## Names

| What | Name |
| :-- | :-- |
| Command line | `wp2cf` |
| .NET tool (NuGet) | `Beehexa.Wp2cf`, command `wp2cf` |
| Claude Code skill | `csharp_wp2cf` (type `/csharp_wp2cf <url>`) |
| Repository | `beehexacorp/csharp_wp2cf` |

## C#, PHP and Astro

- **csharp_wp2cf** is a line-by-line port of php_wp2cf to .NET 9+ (HttpClient, AngleSharp). It builds HTML directly and computes pixel diffs in C#. Node is used only for Playwright screenshots and Wrangler deployments.
- **php_wp2cf** is the reference: PHP with curl, Dom and GD. Both editions write HTML with JSON-valued frontmatter, `content/_data/shells.json`, `fragments.json` and same-path assets in `public/`, and given the same site they produce the same bytes. To get there the C# edition follows PHP rules on purpose: parsing with scripting off, PHP's HTML serialization (attribute values escape only `&`, `"` and U+00A0; template content serialized; xlink/xml prefixes), ASCII-only `\s \w \d \b` in regexes without `/u`, PHP `trim`/`strtolower`/`substr` byte semantics, `html_entity_decode` (HTML 4 names, no `&apos;`), strcmp byte order with stable sorts, `json_encode` formatting (empty map as `[]`, `100.0` as `100`, `\uXXXX` in the query-alias script) and PHP's `mt_srand(7)`/`mt_rand` for compare sampling.
- **wp2cf** uses a Node/Astro site scaffold. Neither the C# nor PHP edition needs Astro or a runtime framework on Cloudflare.

Differences from php_wp2cf: `deploy` supports the **workers.dev preview only** (no production, no custom domain or DNS change); `migrate` serves `dist/` for the visual compare with a built-in .NET server instead of `php -S`; `scripts/shot.mjs` marks a screenshot failed when the page answers with an HTTP error.

### Dependencies

AngleSharp is the only NuGet package: .NET has no built-in HTML5 parser, and AngleSharp implements the WHATWG tree builder and CSS selectors, so pages parse into the same DOM as PHP's Lexbor-based `Dom\HTMLDocument`. Serialization is done by wp2cf itself to match PHP byte for byte. PNG decoding/encoding, JSON writing and the Mersenne Twister are small in-repo code.

## Install

As a .NET tool from NuGet (needs the .NET 9 or newer SDK):

```bash
dotnet tool install -g Beehexa.Wp2cf
wp2cf --version
```

Or from source. Use the .NET 9 or newer SDK and Bash. Visual comparison needs Node plus Playwright/Chromium, or a Chrome/Chromium binary. A Cloudflare token and Node with `npx` are needed only to deploy.

```bash
git clone https://github.com/beehexacorp/csharp_wp2cf.git
cd csharp_wp2cf
export PATH="$PWD/bin:$PATH"
wp2cf --version

mkdir -p ~/.claude/skills
ln -s "$PWD/skills/csharp_wp2cf" ~/.claude/skills/csharp_wp2cf
```

Restart Claude Code if the skill is not visible. The CLI can also be called directly as `./bin/wp2cf`.

## Quick start

```bash
WP2CF_NO_DEPLOY=1 wp2cf migrate https://example.com ./example
WP2CF_NO_DEPLOY=1 wp2cf migrate https://example.com ./example-full --full --concurrency 2
```

The default sample targets home, one content page and one listing when available. Only migrate sites you own or are authorized to migrate.

| Command | Result |
| :-- | :-- |
| `wp2cf migrate <url> [workspace] [--full]` | Survey through compare, then optionally a noindex preview |
| `wp2cf survey <url> --out <ws>` | WordPress check, REST counts, theme/plugins, sitemaps and risks. Exits 3 for non-WordPress. |
| `wp2cf export --out <ws> [--sample] [--no-crawl]` | Fetch REST metadata and crawl, split content and download assets. Reuse raw HTML with `--no-crawl`. |
| `wp2cf scaffold --out <ws>` | Generate Wrangler config, redirects and headers |
| `wp2cf build --out <ws> [--preview]` | Write `dist/` with static pages, sitemap, RSS and 404 |
| `wp2cf verify --out <ws> [--strict-links]` | Check coverage, links and Workers file limits |
| `wp2cf compare --out <ws> --target <url>` | Write desktop/mobile images and `migration/compare/report.json` |
| `wp2cf deploy <ws> preview` | Deploy a noindex workers.dev preview with an existing token |
| `wp2cf summary <ws>` | Print the run's JSON summary |

### Configuration

Read from `~/.config/wp2cf/env` (override with `WP2CF_CONFIG`) or the environment. Explicit environment values take precedence.

| Variable | Meaning |
| :-- | :-- |
| `CLOUDFLARE_API_TOKEN`, `CLOUDFLARE_ACCOUNT_ID` | Existing deploy credentials |
| `WP2CF_WORKSPACE` | Base workspace directory, default `$PWD/wp2cf-sites` |
| `WP2CF_NO_DEPLOY=1`, `WP2CF_NO_COMPARE=1` | Skip deploy or visual comparison |
| `WP2CF_PREVIEW_ZONE` | Recognized in the sibling-compatible scaffold. Ignored by the workers.dev-only deploy command. |
| `WP2CF_NO_PLAYWRIGHT=1`, `WP2CF_CHROME`, `WP2CF_WAIT_MS` | Force or tune the Chrome fallback. It does not scroll, so lazy loading can inflate observed diffs. |
| `PUBLIC_PREVIEW=1` | Add noindex metadata and headers when building |

### What stays dynamic

Forms, search, new comments, checkout and login do not become working static features. Listings are snapshots and JavaScript-only URLs may not be discovered. Assets larger than 25 MiB are reported rather than downloaded. Check `migration/verify.json` and sample coverage before making claims about a full migration.

## Tests

All tests need a sibling PHP checkout (or `PHP_WP2CF_REPO=/path/to/php_wp2cf`), use `WP2CF_CONFIG=/dev/null` and `WP2CF_NO_DEPLOY=1`, and never contact a public site.

| Test | What it checks |
| :-- | :-- |
| `tests/pipeline-parity.sh` | Full and sample `migrate` of both editions on the rich loopback fixture (`tests/fixture.py --rich`: Vietnamese percent-encoded URLs, entities, nbsp, inline SVG with xlink, `<template>`, `<noscript>`, srcset, relative images, forms, `?paged=2` and `?query-9-page=2` links, a Vietnamese page with a pagination alias); diffs `content/`, `public/`, `dist/` and prints coverage and visual diff |
| `tests/export-parity.sh <workspace>` | Re-runs `export --no-crawl`, `scaffold` and `build` of both editions on copies of a saved workspace, offline (all HTTP goes to a closed local proxy port, saved `public/` reused) |
| `tests/build-parity.sh [workspace]` | `build --preview` of both editions on one exported workspace |
| `tests/sample-parity.sh` | Sample run of both editions on the basic fixture: 3/3 coverage and 6 visual comparisons |
| `tests/full-smoke.sh` | Full crawl, query aliases, nested CSS assets and non-WordPress rejection (exit 3) |

Results on 2026-12-07:

| Edition | URL coverage (sample, rich fixture) | Average visual diff (6 desktop/mobile comparisons) |
| :-- | :-- | :-- |
| C# | 100% (3/3) | 0.00% |
| PHP | 100% (3/3) | 0.00% |

`pipeline-parity.sh`: full run 12 content, 10 public, 21 dist files identical; sample run 7, 9 and 15 files identical. `export-parity.sh` on a saved sample workspace of a real Bricks site: 7 content, 163 public and 169 dist files identical.

## Read more on beehexa.com

- [We Moved a 216-Page WordPress Site to Static: Full Results](https://www.beehexa.com/blog/wordpress-to-static-benchmark/), the benchmark behind the numbers
- [Convert WordPress to a Static Site: 4 Methods Compared](https://www.beehexa.com/blog/wordpress-to-static-site/)
- [How to Migrate a WordPress Site to a New Host, or to a Static Site](https://www.beehexa.com/blog/migrate-wordpress-site/)
- [About this edition and the other wp2cf editions](https://www.beehexa.com/resources/open-source/csharp_wp2cf/)
