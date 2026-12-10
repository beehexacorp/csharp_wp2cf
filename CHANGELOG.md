# Changelog

## Unreleased

## 0.1.1

- `wp2cf --version` and the help header read the version from the assembly (the csproj, or the `v*` tag in CI) instead of a hard-coded 0.1.0.
- NuGet package page links to the project page on beehexa.com (`PackageProjectUrl`); the source repository link stays on GitHub. The packaged README now carries the related beehexa.com articles.

## 0.1.0 — early

- Packaged as the `Beehexa.Wp2cf` .NET tool for NuGet (`dotnet tool install -g Beehexa.Wp2cf`); `scripts/shot.mjs` ships inside the package. Publishing runs from a `v*` tag through nuget.org trusted publishing.
- Status early: byte-identical `content/`, `public/` and `dist/` with php_wp2cf 0.1.3 on the rich-fixture pipeline test and on an offline re-export of a real Bricks site.
- Export, survey, scaffold, build, verify, summary and compare ported line by line from php_wp2cf (PHP regex, string, sorting, JSON, HTML serialization and mt_rand semantics).
- `migrate` follows run.sh: exit 0 after the summary even when verify reports problems; builds without noindex unless `PUBLIC_PREVIEW=1`.

- Early C# port of the PHP wp2cf pipeline, with the same CLI name, configuration file and exported content format.
- WordPress survey, REST-assisted crawl, shell and fragment deduplication, static HTML build, URL coverage checks and browser pixel comparisons.
- Workers.dev preview configuration with noindex. Production deployment is not implemented.
- Parity tests against the PHP edition: pipeline (rich fixture), export (saved workspace, offline), build and sample.
