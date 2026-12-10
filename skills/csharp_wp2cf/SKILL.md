---
name: csharp_wp2cf
description: Migrate an authorized public WordPress site to static Cloudflare Workers using the C# wp2cf pipeline. Use when asked for the C# edition or when the user types /csharp_wp2cf <url>.
license: MIT
compatibility: .NET 9+ SDK and Bash. Playwright with Chromium or Chrome/Chromium for visual compare. Node and an existing Cloudflare token for a Workers preview.
metadata:
  version: "0.1.1"
  derived-from: php_wp2cf 0.1.3
---

# csharp_wp2cf

`wp2cf` stands for WP (WordPress) to CF (Cloudflare).

Use the repo's `bin/wp2cf` (two levels above the real path of this skill directory), or `wp2cf` on PATH. C# implements survey, REST and HTML crawl, export, shell detection, asset downloads, scaffold, build, verification, pixel diff and orchestration. AngleSharp parses HTML and HttpClient fetches pages. No Astro or ASP.NET. It is a line-by-line port of php_wp2cf 0.1.3 and writes byte-identical content/, public/ and dist/ on the parity tests (see README). Node remains for `scripts/shot.mjs` (Playwright browser capture) and `npx wrangler@4` (Cloudflare deployment).

1. Confirm authorization to migrate the site. Use `WP2CF_NO_DEPLOY=1 wp2cf migrate <url> <workspace>` for a local sample, or add `--full` for a complete crawl. Keep concurrency low on small origins. The shared config is `~/.config/wp2cf/env`.
2. If survey exits 3, report the WordPress check in `migration/survey.json` and stop. Do not force export. For a sample, check which targets were fetched.
3. Check `migration/verify.json` for missing URLs, truncated crawl, query links, broken assets and large files. For a full run reconcile discovered pages against REST counts, sitemaps and listing pagination. A 100% coverage value applies only to the URLs checked.
4. Review the worst desktop and mobile PNGs in `migration/compare/`. Aim for an average below 2% and no sample above 10%. Read the skip reason if there are no screenshots. No-Playwright Chrome results can exaggerate lazy-load differences.
5. The exported source is `content/pages/` (HTML + JSON-valued frontmatter), `content/_data/{shells,fragments}.json` and assets at their original paths in `public/`. To regenerate content from raw captures, run `wp2cf export --out <workspace> --no-crawl` (pass `--sample` again for a sample).
6. Report unsupported forms, search, checkout/login and oversized files. Deploy only if authorized and an existing token is available. `wp2cf deploy <workspace> preview` uses workers.dev and noindex. Do not change DNS or deploy to production. Report the complete preview URL and the result of `wp2cf summary <workspace>`.
