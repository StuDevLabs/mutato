# Arch 6 — A no-compile test tier for the F# rewriter

**Status:** implemented 2026-11-17 (see `Snippets.Collect` in `tests/FscRewriter.Tests/Snippets.cs`) · **Strength:** proposed as speculative, landed as test-only · **Category:** in-process

## Problem

Every F# rewriter test went through `Snippets.Rewrite`, which runs the real fsc at least three
times: the pristine compile, at least one backstop probe (plus the in-process blame front-run),
and the mutated compile. The C# rewriter tests run in seconds; this suite took 74 s wall and
479 s of CPU on 12 cores.

34 of the 125 tests assert only on the catalog: which sites carry which arms, and what a
carve-out, a gate, a type filter or a file scope leaves out. Those claims are about
**collection**, and the compiles were only overhead for them.

Worse, the backstop masked some of them. A test asserting "this shape is screened at
collection, not left to the backstop" passed whether or not the screen existed, because the
backstop silently dropped the invalid arm. Measured: deleting the `[<Literal>]` carve-out
(`hasLiteralAttr` in `collectExprsAndBindings`) left `Literal_bindings_are_carved_out` passing
through `Rewrite`, and failing through `Collect`.

## What was proposed, and why it didn't land that way

The review proposed exposing the F# rewrite core and putting the fsc calls behind a compiler
port, with a stub adapter and a real one. The seam already existed: `RewriteCore.Run`'s
`noBackstop` (what `MUTATO_NO_BACKSTOP=1` sets) skips the front-run and every probe, and leaves
the in-process parse, collection, splice and parse gate running. A stub compiler that always
says "clean" would be that boolean again, which is a hypothetical seam with one real adapter.
The cost was in the harness, so that is where the change went.

## What landed

- `Snippets.Collect(source, typeFilter, gatedOps, fileGlobs, extraSources)` runs the same
  `RewriteCore.Run` over the same argv with `noBackstop: true`, and does no compile around it.
  It returns a `Catalogued`, the catalog plus the log, which `Rewritten` now extends.
- It rejects a snippet that doesn't parse, because an unparsed file is left unmutated and every
  "not offered" assertion against it would pass vacuously. A type error in the snippet isn't
  caught, and doesn't matter to untyped collection.
- The 34 catalog-only tests moved to `Collect`. The suite went from 74 s to 52 s wall and from
  479 s to 332 s of CPU, with no change to `src/`.

## Rule for new tests

A claim about what collection offers or screens goes on `Collect`. A claim that an arm
compiles, runs, is killed, or survives the parse gate, front-run or backstop goes on `Rewrite`.
The F# front-end proves validity by compiling, not with a semantic model, so it can't be tested
any other way.
