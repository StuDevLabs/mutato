# Scope selectors name members and lines, and a selector that names nothing stops the run

**Status:** accepted, Dec 16 2026; all three slices built. F# owners are named without a signature, see **F# owners**
below. Vocabulary borrowed from dotnet-inspect
([richlander/dotnet-inspect](https://github.com/richlander/dotnet-inspect), `docs/design/type-member-api-representation.md`,
`member-target-resolution.md`, `member-index.md`), which this ADR treats as the reference for how .NET code is named.
Only the vocabulary and the resolution rules are borrowed: the selector grammar and the signature encoding below are
mutato's own, and where they differ from dotnet-inspect's, this ADR says so.

## Context

A coding agent asked to leave no survivors in the code it touched scopes a run to that code. The validation on Dec 16
2026 (ByteSize, mutato 0.9.6, five `claude -p` runs) found the default scope does this well, and one way it fails:

- `--filter` takes declaring-type and namespace prefixes only (`src/Shared/TypeFilter.cs`). Given a member,
  `--filter ByteSizeLib.ByteSize.Clamp`, it matches nothing, and the run reports "completed — no mutants in scope" and
  exits 0. An agent reads that as "Clamp is clean".
- mutato's own output invites the mistake: `survivors`, `results.json` and MCP print each mutant's member as
  `ByteSizeLib.ByteSize.Clamp` (`RunResults.cs`), a string `--filter` cannot take.
- Every comma-separated entry fails the same way. `--filter "Ns.Typo,Ns.Real"` runs `Ns.Real` and says nothing about
  `Ns.Typo`; `--files "Nope*.cs,ByteSize.cs"` likewise.
- There is no way to scope a run to a member, an overload, or a range of lines, short of `--since` against a commit.

dotnet-inspect states the defect as a rule: a string predicate added "without a zero-match guard is [a defect], because
the failure is silent". Its own `-m get_Length` returns an empty result and exits 0, the same bug; this ADR follows its
rules, not that behaviour.

## Decision

### Terms

Taken from dotnet-inspect, so the two tools mean the same thing by the same word:

- A **selector** is what someone writes to say which code a run covers: an entry of `--filter` or `--files`. Each
  selector is an **inventory filter**: it stands for a set (every overload, every matching file), never "the first
  match".
- A member's **canonical signature** is, in mutato, its documentation-comment ID (DocId), the encoding of the C#
  standard's documentation IDs (ECMA-334 Annex D) exactly as Roslyn's `GetDocumentationCommentId()` and FCS's
  `XmlDocSig` write it: `M:ByteSizeLib.ByteSize.Parse(System.String)`, `P:ByteSizeLib.ByteSize.Bytes`,
  `M:ByteSizeLib.ByteSize.#ctor(System.Int64)`, `` M:Ns.T.Sort``1(``0[]) ``,
  `M:Ns.T.System#IConvertible#ToBoolean(System.IFormatProvider)`. dotnet-inspect's canonical signature has the same
  shape (kind prefix, `#ctor`, identity only) but spells parameter types its own way (`#ctor(char,int)`), so the two
  strings are not interchangeable; mutato stores and prints the DocId, and reads either (§2). Identity is read from
  the signature's structure, never recovered from display text.
- A mutant's **owner** is the member it belongs to as a reader of the source sees it (dotnet-inspect's "ultimate
  source owner"):
  - a lambda, anonymous method or local function belongs to the member it is written in;
  - a field or property initializer, static or instance, belongs to that field or property;
  - in F#, a function or value bound inside another binding belongs to the outermost binding FCS gives an `XmlDocSig`
    (the module function, the type's member, or the primary constructor for a class's `let` and `do` code).

  The owner is new, and only for selecting and printing. It does not replace the catalog's `MethodName`, which keeps
  today's attribution for everything that reads it: a static initializer that runs during type initialization stays
  `.cctor` there, so it is still routed cold, and an F# local function keeps its own name there, so handles and the
  run history do not move.
- The **anchor** for a single mutant stays the mutant handle; selectors name code, handles name mutants.

### 1. Zero-match guard

Every selector must name something in the run's code, or the run stops before the baseline with exit 1:

```text
mutato: --filter entry 'ByteSizeLib.ByteSize.Clmap' names no type, namespace or member in ByteSizeLib.
        Did you mean ByteSizeLib.ByteSize.Clamp?
```

- **Each entry on its own.** One entry that matches can't hide another that doesn't.
- **Named, not left in.** An entry is checked against what the targets declare, before other scopes intersect. A
  selector that names real code whose mutants another scope then removes (`--since` with an unchanged method, a member
  with only declarative code, a line range with no mutants on it) is an empty scope, not a miss: the run stops with
  exit 0, as today, but says what matched and why nothing is left ("ByteSize.Clamp matched: no lines changed since
  origin/main").
- **Across targets.** With several targets (ADR 0002), an entry must name something in at least one of them.
- **Suggestions** come from edit distance over the names the targets declare: types, namespaces, members, source files.
- The same applies wherever a selector comes from: the command line, `.mutato/config.json`, MCP `start_run` (as a tool
  error), and a handle recheck. A config whose `files` names a deleted file now stops every run until it is fixed.
- `--exclude-files` is not a selector (it is not a scope, see **Excluded files**) and keeps its behaviour.

### 2. `--filter` names members

`--filter` keeps its name and its type and namespace prefixes, and gains members:

| Selector | Selects |
|---|---|
| `ByteSizeLib` | every type in the namespace (as today) |
| `ByteSizeLib.ByteSize` | the type and its nested types (as today) |
| `ByteSizeLib.ByteSize.Parse` | every overload of `Parse` |
| `ByteSizeLib.ByteSize.Parse(string, IFormatProvider)` | that overload |
| `M:ByteSizeLib.ByteSize.Parse(System.String)` | that overload, by its canonical signature |
| `ByteSizeLib.ByteSize.LargestWholeNumberBinarySymbol` | the property: both accessors and its initializer |
| `ByteSizeLib.ByteSize..ctor`, `ByteSizeLib.ByteSize.ctor` | every instance constructor's body |
| `ByteSizeLib.ByteSize..cctor`, `ByteSizeLib.ByteSize.cctor` | the static constructor's body |
| `Ns.T.System.IConvertible.ToBoolean` | `T`'s explicit implementation of `IConvertible.ToBoolean` |
| `ByteSizeLib.ByteSize.op_Addition`, `…operator +`, `…+` | the `+` operator |
| `Ns.Grid.this[]`, `Ns.Grid.Item` | the indexer |

- **Resolution.** A selector without a `T:`/`M:`/`P:`/`F:`/`E:` prefix is read by finding its longest dotted prefix
  that names a type or namespace the targets declare (nested types count, spelled `Outer.Inner` or `Outer+Inner`):
  - the prefix is the whole selector: a type or namespace selector, as today (dotnet-inspect's "exact complete type
    wins");
  - otherwise the prefix must name a type, and the rest names one of that type's members: a simple name (`Clamp`,
    `op_Addition`, `.ctor`), or for an explicit interface implementation the interface's name and the member
    (`System.IConvertible.ToBoolean`, `` IEnumerable`1.GetEnumerator ``), matched against the DocId's
    `System#IConvertible#ToBoolean`;
  - a prefix that names only a namespace, or a rest that names no member of the type, is a miss (§1).

  For `Ns.Outer.Inner.System.IDisposable.Dispose` the longest type prefix is `Ns.Outer.Inner`, so the member is
  `Inner`'s explicit `IDisposable.Dispose`. dotnet-inspect peels one segment and spells explicit implementations
  with an `explicit:` qualifier instead; mutato's rule reads the member's name as C# declares it, without one.
- **Spellings accepted** for the same member, each mapped onto the canonical signature:
  - accessor names (`get_Bytes`, `set_Bytes`) as their property;
  - operators by metadata name (`op_Addition`), by `operator +`, or by the bare token;
  - constructors as `.ctor` or `ctor`, the static constructor as `.cctor` or `cctor`. Each selects the constructor
    body only: initializers are selected through their field or property (their owner), or with the type;
  - generic arity as `` Sort`1 `` or `Sort<T>`.
- **The short overload form** `Name(T1, T2)` matches each parameter type by its full name, its simple name or its C#
  keyword (`string`, `System.String`, `String`); `Name()` is the parameterless overload.
- **A prefixed selector is a signature.** `M:Ns.T.Parse(System.String)` is compared with each member's DocId
  structurally, parameter types by the same rule as the short form, so a dotnet-inspect canonical signature
  (`M:System.String.#ctor(char,int)`) selects the same member as the DocId.
- **Case is ignored**, in the type part too. Two names that differ only in case are both selected: an inventory filter
  holds both.
- **A member selects every mutant it owns** (see **owner** above): its lambdas and local functions with it, and an
  initializer with its field or property, whatever the catalog's `MethodName` says.
- **Where it applies.** The type part still narrows the compile in csc-mutato and fsc-mutato, so a member selector costs
  no more instrumentation than its type. The member part is matched in the CLI against each mutant's owner signature,
  so C# and F# behave the same. The wrappers record the canonical signatures their reached types declare, so the guard
  can tell "names no member" from "member with no mutants".

### 3. Output a selector can take back

Wherever a mutant's member is printed (`survivors`, `results.json`, MCP `list_survivors` and `get_mutant`, the HTML
report), it is printed as a selector `--filter` accepts:

- `member`: the owner as `Type.Member`, with the source name of a property, indexer or event rather than its accessor
  (`ByteSizeLib.ByteSize.LargestWholeNumberBinarySymbol`, not `get_…`), and operators and constructors by metadata name;
- `signature`: the owner's canonical signature, beside it, where an overload has to be told apart.

The catalog's `MethodName` does not change: the mutant handle and the run history key on it (`MutantKeys.Readable`), so
handles stay the same and no verdict epoch bump is needed. The owner's canonical signature is a new catalog field.

### 4. `--files` takes line ranges

A `--files` entry may end in a line range, `glob:START-END` or `glob:LINE`:

```text
--files "src/ByteSizeLib/ByteSize.cs:400-420"
```

- A mutant is selected when its span overlaps the range, the same rule `--since` applies to changed lines.
- The range applies to each file the glob matches.
- A range that starts past a matched file's end is a miss (§1). A range inside the file that no mutant overlaps is an
  empty scope.
- `glob:LINE` is `glob:LINE-LINE`.
- Only a trailing `:digits` or `:digits-digits` is a range, so a glob never needs escaping for it.

### F# owners

fsc-mutato reads untyped syntax unless its typed tier is on, so it has no `XmlDocSig` to give. An F# owner is the
outermost named binding around the mutant, by name alone: `Ns.Module.parse`, `Ns.Type.Member`, with no kind prefix
and no parameters. So for F#:

- a selector's parameter list or kind prefix is not compared: `Ns.Module.parse(string)` selects every `parse`;
- code in a class's `let` belongs to that `let` (`Ns.Type.twice`), not to the primary constructor;
- `member` is printed and `signature` is left out.

C# owners and selectors are as §2 and §3 say.

### Combining

Scopes intersect, as today: `--since`, `--filter`, and `--files` with or without ranges each narrow the others. A
handle recheck keeps the selectors of the run it rechecks.

## Considered and rejected

- **dotnet-inspect's `Name:N` overload index.** Its order is the overload order in the type, which moves while the
  agent that asked edits the file. The canonical signature and the short `Name(T1, T2)` form name an overload by what
  it is.
- **dotnet-inspect's `Name~digest` anchors.** Opaque to a reader. Mutant handles already anchor single mutants.
- **Short type names** (`ByteSize.Clamp`). dotnet-inspect resolves a short type name by taking the first match in
  surface order, silently. A selector keeps the full type name, and a miss whose tail matches a declared type suggests
  its full name.
- **Separate `--member` and `--lines` options.** `--filter` already answers "which code" and `--files` "which files";
  members and ranges refine those answers rather than add axes.
- **`#L400-L420` ranges.** `file:line` is what compilers, `grep -n` and agents' file readers print.
- **Case-sensitive matching.** A selector that differs from the code only in case is almost always a typo, and
  ignoring case only ever adds matches, so existing configs keep everything they select.
- **Matching against the printed member string.** Display text varies by language and by what each printer chooses
  to show; matching reads the signature's parts.
- **Globs in member names.** Prefixes cover namespaces and types; no use case yet for `Parse*`.

## Consequences

- An agent copying a member from `survivors` into `--filter` gets that member. A typo stops the run with a suggestion
  instead of a false all-clear.
- A stale entry in a checked-in config stops runs until it is fixed: an entry that names nothing was never doing what
  its author meant.
- The catalog gains one field per mutant (the owner's canonical signature) and each wrapper's sidecar a list of declared
  signatures. The F# catalog parity test covers both.
- `--filter`'s help text, the MCP `start_run` and `list_survivors` descriptions, and the configuration docs change from
  "type or namespace prefix" to "type, namespace or member".

## Slices

1. The zero-match guard for today's selectors: type and namespace prefixes and `--files` globs, with suggestions.
   It needs no catalog change and ends the false all-clear for every entry that names nothing.
2. Member selectors and the paste-back output: canonical signature in both catalogs, the peel rule and the
   spellings, `member` and `signature` in every output.
3. Line ranges on `--files`.
