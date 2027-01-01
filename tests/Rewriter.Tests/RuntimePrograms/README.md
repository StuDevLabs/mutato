# Programs from the .NET runtime's tests

`RuntimeProgramTests` runs each of these untouched and with its mutants woven in but inactive, and expects the same
result and the same printed output. They are copied from [dotnet/runtime](https://github.com/dotnet/runtime) v10.0.0,
`src/tests`, where they test the JIT. Most check themselves: an entry point returns 100, or returns nothing and throws
if something is wrong. `strswitch2` and `Test_CSharp_Peer_1` only print what they did. They are under the MIT licence,
which each file's header names.

They end in `.txt` so that neither the project nor the formatter takes them as code of its own. Only line endings and
byte order marks differ from the originals.

**How they were chosen.** Four are here because the rewriter once got them wrong (`mixed2`, `Regression5`,
`GitHub_65690`, `Runtime_64764`). The rest were picked from about 900 that are short, fast and single-threaded, each
for the kinds of syntax it adds to the ones before it. To add one, drop it here with its header, if it needs nothing of
xUnit but `[Fact]`.

| Program | From `src/tests/` |
|---|---|
| `mixed2` | `JIT/Directed/perffix/primitivevt` |
| `Regression5` | `JIT/opt/Regressions` |
| `GitHub_65690` | `JIT/Regression/JitBlue/GitHub_65690` |
| `Runtime_64764` | `JIT/Regression/JitBlue/Runtime_64764` |
| `Runtime_55140` | `JIT/Regression/JitBlue/Runtime_55140` |
| `GitHub_13561` | `JIT/Regression/JitBlue/GitHub_13561` |
| `GitHub_16210_1` | `JIT/Regression/JitBlue/GitHub_16210` |
| `GitHub_15718` | `JIT/Regression/JitBlue/GitHub_15718` |
| `GitHub_24657` | `JIT/Regression/JitBlue/GitHub_24657` |
| `Runtime_59298` | `JIT/Regression/JitBlue/Runtime_59298` |
| `andnotcontained` | `JIT/opt/ForwardSub` |
| `strswitch2` | `JIT/Regression/VS-ia64-JIT/M00/b111192` |
| `TypedReference` | `JIT/Directed/TypedReference` |
| `TypeTestFolding` | `JIT/opt/ValueNumbering` |
| `Runtime_113658` | `JIT/Regression/JitBlue/Runtime_113658` |
| `overload` | `JIT/opt/Devirtualization` |
| `GitHub_15077` | `JIT/Regression/JitBlue/GitHub_15077` |
| `superlong` | `JIT/Methodical/int64/superlong` |
| `Runtime_95347` | `JIT/Regression/JitBlue/Runtime_95347` |
| `headmergeexception` | `JIT/opt/HeadTailMerge` |
| `CopyProp` | `JIT/opt/AssertionPropagation` |
| `Runtime_96174` | `JIT/Regression/JitBlue/Runtime_96174` |
| `IndexingSideEffects` | `JIT/Methodical/Arrays/misc` |
| `DevDiv2_8863` | `JIT/Regression/Dev11/DevDiv2_8863` |
| `b71120` | `JIT/Regression/CLR-x86-JIT/V1-M12-Beta2/b71120` |
| `Test_CSharp_Peer_1` | `JIT/Directed/CheckedCtor` |
| `Runtime_86538` | `JIT/Regression/JitBlue/Runtime_86538` |
| `b184799` | `JIT/Regression/VS-ia64-JIT/V2.0-Beta2/b184799` |
| `GitHub_18332` | `JIT/Regression/JitBlue/GitHub_18332` |
