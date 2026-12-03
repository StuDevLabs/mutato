# Mutato.Testing

Optional test-side hooks for [Mutato](https://mutato.dev), mutation testing for .NET.

Some mutants don't make a test fail; they make it hang. An inflated delay or a broken completion
condition leaves a test waiting forever. Mutato's outer timeout always catches these, but it is
the slow path. Wiring these hooks into the places where your tests already control time or
waiting turns many hangs into fast in-process kills:

- `MutationTesting.CancellationToken`: a token that is cancelled when the active mutant overruns.
- `MutationTesting.DeclareOperationSize`: declares the size of an operation (a delay, a retry
  count). Mutato learns each test's normal range, and a mutant that asks for far more is killed
  at the request.
- `MutationTimeGuard.Wrap`: wraps a `TimeProvider` (for example `FakeTimeProvider`) so a mutant
  that inflates a delay is caught as soon as the test waits on it.

The hooks are **inert under a normal test run**; they only engage when the `mutato` tool is
driving. Referencing the package also marks the test project, so `mutato` prefers it during
discovery. The assemblies are strong-named.

```bash
dotnet add package Mutato.Testing
```

`mutato init --hooks` adds the package for you, at the same version as the tool. You need the
[`dotnet-mutato`](https://www.nuget.org/packages/dotnet-mutato) tool to run mutation tests.

Guide: <https://mutato.dev/docs/hooks>
