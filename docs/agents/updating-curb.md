# Updating Curb (or Fantomas)

Curb formats C#, F# (by driving Fantomas) and project/solution XML; both tools are pinned in
`dotnet-tools.json`, and the `format` workflow fails on any file a new version would change. A
version bump is therefore a reformat, and ships as three commits in one PR:

1. **Read the release notes first**: `gh release view <tag> -R nullean/curb` (and Fantomas's
   changelog for a Fantomas bump). A release can start formatting a new language or file kind;
   the notes say which files the reformat will touch, and anything new belongs in
   `scripts/format-changed.sh`'s and `scripts/format-before-commit.sh`'s patterns and
   `format.yml`'s `paths`.
2. **Bump** the version in `dotnet-tools.json`, then `dotnet tool restore`. Keep `curb-cli` the
   **last** entry under `tools`: on a cold NuGet cache, `dotnet tool restore` validates a tool
   listed after the RID-specific `curb-cli` package against curb's command list and fails
   (`The command "fantomas" ... is not contained in the package with Package Id fantomas`).
   It passes locally on a warm cache, so only CI shows it; `format.yml` checks the order.
3. **Commit the bump** with any config or script changes it needs.
4. **Reformat** with `dotnet curb format .` and commit that alone, with nothing else in it.
5. **Add the reformat commit's full SHA** to `.git-blame-ignore-revs` under a comment naming it,
   and commit that.
6. **Check a cold restore** before pushing:
   `HOME=$(mktemp -d -p ~/.cache) NUGET_PACKAGES=$HOME/nuget dotnet tool restore`.
7. Merge the PR with a **merge commit**, never squash, so the SHA in `.git-blame-ignore-revs`
   survives.

Renovate opens no PRs for `curb-cli` or `fantomas` (see `renovate.json`); bumps go through
this checklist.
