> **Historical; superseded by [docs/realworld/TARGETS.md](../realworld/TARGETS.md).** This July
> list is stale: its "VSTest-only projects are out" rule no longer holds, and many of its picks
> have since been trialled. Check TARGETS.md for status before picking anything from here.

# Scouting: streak-target candidates across the four fresh dimensions

Resolution asset for [Scout streak-target candidates across the four fresh dimensions](https://github.com/slang25/mutato/issues/47) (child of the [4-clean-run OSS streak map](https://github.com/slang25/mutato/issues/46)).

Charted **2026-07-12**. Every candidate below was verified against the live default-branch files on GitHub (test `.csproj`, `global.json`, CI workflow) — not from memory. The gating fact is **MTP capability**: mutato only runs suites on Microsoft Testing Platform. A project qualifies via one of:

- **xunit.v3** — `xunit.v3.mtp-v2` package, **or** plain `xunit.v3` 3.x + `OutputType=Exe` (xunit.v3 always emits an MTP-native exe; mutato bound this shape first-try on lunr-core and ZLinq).
- **TUnit** — MTP-native (already heavily covered; not a fresh dimension).
- **MSTest 3.x/4.x** — `Sdk="MSTest.Sdk"` or `<EnableMSTestRunner>true</EnableMSTestRunner>` + `OutputType=Exe`.
- **NUnit** — `NUnit3TestAdapter` **≥ 6.0** (MTP 2.0) with `<EnableNUnitRunner>true</EnableNUnitRunner>` + `OutputType=Exe`. See Dimension 2 verdict.

Plain VSTest-only projects (xunit v2, or `Microsoft.NET.Test.Sdk` without an MTP runner) are **out** — they get the fail-fast from [Fail fast with a clear message on VSTest-only test projects](https://github.com/slang25/mutato/issues/50), not a streak run.

**Excluded** (already-run, per the 16 `docs/REALWORLD-*.md` logs): Polly, JustSaying, Brighter, Splat, Shouldly, EnumerableAsyncProcessor, LocalSqsSnsMessaging, lunr-core, Humanizer, ParsecSharp, SuperLinq, PolyType, Nerdbank.MessagePack, ZLinq, Dekaf.

---

## Dimension 1 — MSTest-native on MTP

All three run **MSTest 4.x** via `Sdk="MSTest.Sdk"` + `global.json` `"test":{"runner":"Microsoft.Testing.Platform"}`.

| Rank | Repo | Framework / MTP | TFMs | CI | Size | Notes |
|---|---|---|---|---|---|---|
| **1** | **[dorssel/dotnet-aes-extra](https://github.com/dorssel/dotnet-aes-extra)** | MSTest.Sdk **4.3.0** | test `net10.0`; lib `netstandard2.0` | green `master` | ~11 test files, **zero external deps** | Lowest-risk MTP validation. SDK pinned `10.0.301`, no prerelease. Pure crypto unit tests. |
| 2 | [microsoft/PowerApps-Tooling](https://github.com/microsoft/PowerApps-Tooling) | MSTest.Sdk **4.0.2** | `net48;net8.0;net10.0` | green `master` | ~40 test files | Meatiest/most mainstream (MS-maintained). **Pass `--tf net10.0`** (net48 is Windows-only). FluentAssertions v8. |
| 3 | [dorssel/dotnet-debounce](https://github.com/dorssel/dotnet-debounce) | MSTest.Sdk **4.3.0** | test `net10.0` | green `master` | ~8 test files | Same clean setup as #1. Timing/throttle tests → minor flake risk under load. |

**First try:** `dotnet-aes-extra` — strict pinned SDK, single test TFM, no external deps → baseline should be green first try. Then `PowerApps-Tooling` for a meatier MS run (remember `--tf net10.0`).

## Dimension 2 — NUnit-on-MTP

**VERDICT: YES — NUnit-on-MTP ships as stable GA, not a preview.** NUnit runs on MTP via `NUnit3TestAdapter`: **v5.0+ = MTP 1.x, v6.0+ = MTP 2.0**; current release **6.2.0 (2026-03-21)**. Enabled per-project with `<EnableNUnitRunner>true</EnableNUnitRunner>` + `<OutputType>Exe</OutputType>`. As of 2026 all four frameworks (xunit.v3, NUnit, MSTest 3.x, TUnit) ship MTP runners — NUnit is no longer VSTest-only. **No backfill needed; the dimension stands.**

Evidence: [MS Learn NUnit-runner intro](https://learn.microsoft.com/en-us/dotnet/core/testing/unit-testing-nunit-runner-intro), [NUnit docs — NUnit & MTP](https://docs.nunit.org/articles/vs-test-adapter/NUnit-And-Microsoft-Test-Platform.html), [NuGet NUnit3TestAdapter history](https://www.nuget.org/packages/NUnit3TestAdapter), [.NET blog — MTP adoption](https://devblogs.microsoft.com/dotnet/mtp-adoption-frameworks/), origin issue [nunit3-vs-adapter#1152](https://github.com/nunit/nunit3-vs-adapter/issues/1152).

**Caveat:** adapter **5.0.x = MTP 1.x** may collide with mutato's MTP-2.2.3 host pin (same class as the EnumerableAsyncProcessor MTP-1.x finding). **Prefer adapter 6.x targets.**

| Rank | Repo | Framework / MTP | Notes |
|---|---|---|---|
| **1** | **[nsubstitute/NSubstitute](https://github.com/nsubstitute/NSubstitute)** | NUnit **4.5.1** + adapter **6.1.0 (MTP 2.0)**; global.json MTP runner | Healthiest (2,961★, CI green 2026-07-12). Also mock-library itself → doubles as a mocking-domain datapoint. Test project multi-targets incl `net462` → pin `--tf net8.0`/`net10.0`. DynamicProxy-heavy → expect proxy-path survivors. |
| 2 | [dgg/nmoneys](https://github.com/dgg/nmoneys) | NUnit **4.3.2**; single `net10.0` | Ideal mutation domain (money arithmetic/rounding/formatting). ⚠️ **adapter 5.0.0 = MTP 1.x** — smoke-test the host first; bump to 6.x locally if it bricks. |
| 3 | [JasonBock/SpackleNet](https://github.com/JasonBock/SpackleNet) | NUnit **4.4.0** + adapter **6.0.1 (MTP 2.0)** | Cleanest MTP-2.0 config; small utility lib. ⚠️ **no CI workflow** — health unconfirmed; treat as clean lab rat. |

Deeper pool exists (`EnableNUnitRunner` code search is well-populated): NAudio (Windows-only test projects), Verify, dotnet-libp2p (async/network-heavy), Rocks, foundationdb-dotnet-client, Eto. Dimension is live and well-stocked.

**First try:** `NSubstitute` (health) or `SpackleNet` (clean small target). Keep `nmoneys` for the ideal domain but verify its MTP-1.x adapter first.

## Dimension 3 — ASP.NET Core integration suite

All three are xunit.v3-family, MTP-capable, and **self-contained (no DB/container/external service)** — the key filter (rejected the many NUnit/xunit-v2 + Testcontainers clean-architecture templates, e.g. alex289/CleanArchitecture, eShopOnWeb, Wolverine.Http).

| Rank | Repo | Framework / MTP | Integration shape | CI | Notes |
|---|---|---|---|---|---|
| **1** | **[JasperFx/alba](https://github.com/JasperFx/alba)** | plain **xunit.v3 3.2.2** + `OutputType=Exe` | entire 63-file suite bootstraps in-memory hosts; wraps WebApplicationFactory/TestServer | green 2026-07-11 | Lowest infra-risk: **no ports/certs/DB/signing**. Pass `--tf net10.0`. Uses Verify snapshots (env-sensitive but CI-green). |
| 2 | [ThreeMammals/Ocelot](https://github.com/ThreeMammals/Ocelot) | `xunit.v3.mtp-v2` **4.0.0-pre.128** + `UseMicrosoftTestingPlatformRunner` | 71-file acceptance suite spins real in-memory ASP.NET hosts (gateway + downstreams over HTTP) | green 2026-07-11 | Richest real-gateway stress (8.7k★). ⚠️ **bleeding-edge prerelease xunit.v3 4.0**; binds **real localhost Kestrel ports + HTTPS pfx** → port/cert flake under parallel workers (low `--concurrency` / `--test-class`). `--tf net10.0`. |
| 3 | [FastEndpoints/FastEndpoints](https://github.com/FastEndpoints/FastEndpoints) | **xunit.v3** + `OutputType=Exe`, single `net10.0` | 38-file suite via `AppFixture` (WAF wrapper) over a `TestHarness/Web` app | green (release-time only) | Popular (~11k★). ⚠️ **strong-named/signed + IVT** → verify mutato's csc-wrapper preserves the strong name (known csc-wrapper sharp edge). FakeItEasy. Single TFM = no `--tf` needed. |

**First try:** `alba` — pure in-memory hosts, no infra, the exact shape mutato has cleared before. Then `Ocelot` for gateway stress (watch prerelease xunit + port/cert concurrency). `FastEndpoints` third, verify signing/IVT up front.

## Dimension 4 — Mocking-heavy codebase

The mock-heavy **AND** MTP-capable pool is genuinely thin — most Moq/NSubstitute-saturated repos (Octokit, Hangfire, HealthChecks) are still xunit v2/VSTest and were rejected. Three MTP-native finds:

| Rank | Repo | Framework / MTP | Mocking | CI | Notes |
|---|---|---|---|---|---|
| **1** | **[cake-build/cake](https://github.com/cake-build/cake)** | `xunit.v3.mtp-v2` **3.2.2**; global.json MTP runner | **NSubstitute 5.3.0** — `Substitute.For` in **100+ test files** | green `develop` | Large (~11 test projects, thousands of tests). Plain net8/net10 TFMs (macOS-safe). Verify snapshots + StyleCop (mutato demotes warnaserror). |
| 2 | [coverlet-coverage/coverlet](https://github.com/coverlet-coverage/coverlet) | `xunit.v3.mtp-v2` + `UseMicrosoftTestingPlatformRunner`; global.json MTP runner | **Moq** — `Mock<` in **38 files** (the Moq axis) | ⚠️ mixed | Azure nightly green, but GHA `coverlet-MTP` leg last recorded **failing** (2025-12-08) — **verify current CI first**. IL-instrumentation tool → some process-spawning/reflection tests. |
| 3 | [MvvmCross/MvvmCross](https://github.com/MvvmCross/MvvmCross) | `xunit.v3.mtp-v2` **3.2.0** + runner flags | **NSubstitute 5.3.0** + dedicated `Mocks/` folder | ⚠️ one build leg failing | ⚠️ mutation target multi-targets to **platform TFMs** (android/ios/macos/tvos) → needs MAUI workloads to build; `--tf net10.0` for the common head. Ranks 3rd on yak-shaving. |

Rejected: MagicOnion (xunit.v3 pinned to ancient **1.0.0** = MTP-v1 risk), Octokit/HealthChecks/Ocelot-main (xunit v2), vs-streamjsonrpc/FusionCache (MTP but hand-rolled doubles, not Moq/NSubstitute).

**First try:** `cake` — green CI, NSubstitute-saturated, unambiguous MTP config, macOS-safe TFMs. Then `coverlet` for the **Moq** style specifically (verify its CI first).

## Backup dimensions

### A) Multi-targeting-heavy

The clean "4+ TFMs **and** config-verified MTP, no caveats" repo **does not appear to exist** in the mainstream right now — heavy multi-targeters are stuck on xunit v2/VSTest; the confirmed-MTP AArnott repos top out at 3 TFMs.

| Rank | Repo | Framework / MTP | TFMs (macOS-visible) | Notes |
|---|---|---|---|---|
| **1** | **[microsoft/vs-threading](https://github.com/microsoft/vs-threading)** | `xunit.v3.mtp-v2` + `OutputType=Exe`; global.json MTP runner | `netstandard2.0;net472;net8.0` (3) | Bulletproof MTP gate. HIGH yak-shaving: CsWin32 gen, StyleCop, PublicApiAnalyzers, net472-on-macOS uncertainty. Test project reduces to net8.0 off-Windows. |
| 2 | [dotnet/Nerdbank.Streams](https://github.com/dotnet/Nerdbank.Streams) | `xunit.v3.mtp-v2` + `UseMicrosoftTestingPlatformRunner` | `net8.0;netstandard2.0;netstandard2.1` (3) | ⚠️ product `<Compile Include>`s a **git submodule** → needs `--recurse-submodules` (shallow clone breaks build). |
| 3 | [StackExchange RESPite](https://github.com/StackExchange/StackExchange.Redis) (the `src/RESPite` lib) | **plain xunit.v3** (no MTP flag, still carries VSTest bridge) | `net461;netstandard2.0;net472;net6.0;net8.0;net10.0` (**6**) | Only real 4+-TFM hit. MTP by xunit.v3-nativeness, not config (mutato bound this profile twice before). Scope to `RESPite.Tests` (in-memory; the Redis lib needs a live server). warnaserror + in-repo analyzer + SNK/IVT. |

**Pick:** `vs-threading` for a bulletproof MTP gate (accept 3 TFMs + heavy yak-shaving), or `RESPite` for real 6-TFM stress if plain-xunit.v3 counts as MTP-capable (it does for mutato).

### B) Windows-leaning

The whole classic Windows-forensics-parser space (the natural pure-managed cross-platform fit — EricZimmerman tools, AsmReader, PeNet, DiscUtils) is locked to NUnit/xunit-v2 and fails the MTP gate.

| Rank | Repo | Framework / MTP | Runnable on macOS? | Notes |
|---|---|---|---|---|
| **1** | **[ironfede/openmcdf](https://github.com/ironfede/openmcdf)** | **MSTest 4.2.1** `EnableMSTestRunner` + global.json MTP runner | **✅ yes** | OLE2/MS-CFB compound-file parser (behind legacy Office/`.msg`/`.msi`). Win32/COM `StructuredStorage` project is `windows`-gated → **excluded on macOS**; pure-managed parser tests run under net8.0/net10.0. Would be mutato's **first MSTest target** (overlaps Dim 1's path). green CI, 384★. |
| 2 | [lepoco/wpfui](https://github.com/lepoco/wpfui) | **xunit.v3 3.2.2** + `UseMicrosoftTestingPlatformRunner` | **⚠️ build-only** | Genuine WPF (`UseWPF`, `net10.0-windows`). mutato can BUILD (`EnableWindowsTargeting`) but the suite needs WindowsDesktop runtime to RUN → cannot run on macOS. Use as a "build-but-not-run" WPF datapoint only. |

**Pick:** `openmcdf` is the one Windows-leaning lib whose suite actually runs cross-platform under MTP. `wpfui` only if a genuine WPF build datapoint is wanted.

---

## Cross-cutting notes for the streak runs

- **NSubstitute straddles two dimensions** (NUnit-on-MTP **and** mock-heavy). Assign it to the **NUnit** slot (rarer capability) and let **cake** carry the mocking slot — one repo can't fill two streak entries.
- **MTP-1.x adapter trap:** mutato's warm host pins MTP 2.2.3. Prefer NUnit adapter **≥6.x** and avoid xunit.v3 **1.0.0** (MagicOnion) / MSTest MTP-1.x. `nmoneys` (adapter 5.0.0) and MagicOnion are the known-risky ones — smoke-test or skip.
- **The MSTest path gets exercised regardless** — Dim 1 leads (dotnet-aes-extra) and the openmcdf backup are both MSTest.Sdk/`EnableMSTestRunner`. `EnableMSTestRunner` (openmcdf) vs `Sdk="MSTest.Sdk"` (dim 1) are two distinct MTP entry shapes worth confirming both bind.
- **Standard steering that does NOT reset the streak:** `--tf net10.0` (multi-target libs), `--test-class`/`--concurrency` (Ocelot ports), `--recurse-submodules` (Nerdbank.Streams). All documented CLI/target yak-shaving per the map's rules.
- **Runs are gated:** per the map, streak runs start only **after the pre-seeded rough-edge tickets (#48–#52) close** — this pool feeds those runs; it does not authorize starting them.
