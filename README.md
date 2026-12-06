# wp2cf (C# edition)

Migrate a public WordPress site to static HTML on Cloudflare Workers. wp2cf keeps the original URL paths and theme assets, checks coverage against the old site, and compares the result visually in a browser.

**Status — early (0.1.0).** This port has local fixture tests against the PHP edition. Coverage is measured against discovered URLs, not against every URL WordPress could serve. Verify a real site before any cutover.

## Names

| What | Name |
| :-- | :-- |
| Command line | `wp2cf` |
| .NET executable | `wp2cf` (source build, no published NuGet tool) |
| Claude Code skill | `csharp_wp2cf` (type `/csharp_wp2cf <url>`) |
| Repository | `beehexacorp/csharp_wp2cf` |

## C#, PHP and Astro

- **csharp_wp2cf** uses .NET 9+, HttpClient and AngleSharp. It builds HTML directly and computes pixel diffs in C#. Node is used only for Playwright screenshots and Wrangler deployments.
- **php_wp2cf** uses PHP with curl, Dom and GD. Both editions write HTML with JSON-valued frontmatter, `content/_data/shells.json`, `fragments.json` and same-path assets in `public/`. They can build the same exported workspace. AngleSharp and PHP's DOM can serialize some markup differently, so independently exported trees are not expected to be byte-identical.
- **wp2cf** uses a Node/Astro site scaffold. Neither the C# nor PHP edition needs Astro or a runtime framework on Cloudflare.

This release explicitly supports **workers.dev preview only**. It does not deploy to a custom domain or change DNS. C# builds retain earlier output in sibling backup directories rather than deleting it.

## Install

Use the .NET 9 or newer SDK and Bash. Visual comparison needs Node plus Playwright/Chromium, or a Chrome/Chromium binary. A Cloudflare token and Node with `npx` are needed only to deploy.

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

With a sibling PHP checkout (or `PHP_WP2CF_REPO=/path/to/php_wp2cf`), run `tests/build-parity.sh` to compare output byte for byte, including sitemap, RSS, assets and preview headers. Pass a workspace as the only argument to test an existing export. Run `tests/sample-parity.sh` for coverage and desktop/mobile visual metrics on a deterministic loopback WordPress fixture. No credentials or deploy are used. On the fixture both editions covered 3/3 URLs with a 0.00% average visual diff across 6 desktop/mobile comparisons. The shared fixture export produced 11 byte-identical build files. Run `tests/full-smoke.sh` for the full crawl, query aliases, nested CSS assets and non-WordPress rejection.

[MIT](LICENSE)
