#!/usr/bin/env python3
"""Frequency scan behind section 2 of docs/FSHARP-CORPUS.md.

    python3 scan.py <label> <source-root>

Counts text occurrences of each ranked row's shape across every `.fs` under
<source-root>, skipping `obj/`, `bin/` and `.git/`.

**These are ceilings, not site counts.** The roadmap's standing §9 law: a grep of a
superset scaled by a guessed fraction has missed by an order of magnitude in every
tranche. Read the output to answer *"can this corpus contain the row at all?"*, never
*"how many mutants will the row emit?"*.

Two rows are deliberately NOT computed here and are taken with their own greps, because
a single-line regex gets them wrong:

  * **active-pattern definitions** — `let (|Foo|Bar|)` contains `|` inside the banana
    clips, so the obvious pattern under-counts badly. Use `grep -rohE "let +\\(\\|[A-Za-z]"`.
  * **`if <cond> then <call>` where the call is on the NEXT line** — F# wraps these
    constantly. See the `failf` counter in issue #274 for the two-line form.

Point <source-root> at the directory the project actually COMPILES. Fantomas.FCS builds
the F# compiler from `fantomas/.deps/<commit>/`, not from `src/Fantomas.FCS`: scanning
the project directory alone under-counts it by 27,000 lines and misses both `dprintf`
declarations.
"""
import sys
import os
import re

if len(sys.argv) != 3:
    sys.exit(__doc__)

label, root = sys.argv[1], sys.argv[2]

files = []
for dirpath, dirnames, filenames in os.walk(root):
    dirnames[:] = [d for d in dirnames if d not in ("obj", "bin", ".git")]
    files.extend(os.path.join(dirpath, f) for f in filenames if f.endswith(".fs"))

text = ""
lines = 0
for f in files:
    with open(f, encoding="utf-8", errors="replace") as fh:
        t = fh.read()
    text += t + "\n"
    lines += t.count("\n")

PRINTF = (r"(?:sprintf|printf|printfn|eprintf|eprintfn|failwithf|kprintf|ksprintf"
          r"|fprintf|fprintfn|bprintf|Printf\.\w+)")
RAISE = r"(?:failwithf|failwith|invalidArg|invalidOp|nullArg)"

ROWS = [
    ("let inline",                      r"\blet inline\b"),
    ("Math.*",                          r"\bMath\.\w+"),
    ("DateTime/TimeSpan .From*/.Add*",  r"\b(?:DateTime|TimeSpan)\.(?:From|Add)\w*"),
    ("string methods",                  r"\.(?:StartsWith|EndsWith|IndexOf|LastIndexOf|Substring"
                                        r"|TrimStart|TrimEnd|ToUpper|ToLower|ToUpperInvariant"
                                        r"|ToLowerInvariant|PadLeft|PadRight|Contains)\("),
    (".Replace(",                       r"\.Replace\("),
    (">> << >=> <=<",                   r"(?<![\w>=<])(?:>>|<<|>=>|<=<)(?![\w>=<])"),
    ("sibling names",                   r"\b(?:List|Array|Seq|Option|Result)\.(?:map|filter|exists"
                                        r"|forall|head|last|tryHead|tryLast|fold|foldBack|find"
                                        r"|tryFind|findIndex|tryFindIndex|skip|take|sort"
                                        r"|sortDescending|min|max|isEmpty)\b"),
    ("|> stages",                       r"\|>"),
    ("when",                            r"\bwhen\b"),
    ("Some",                            r"\bSome\b"),
    ("ValueSome",                       r"\bValueSome\b"),
    ("char literals",                   r"'(?:\\.|[^'\\])'"),
    ("Option.defaultValue/defaultArg",  r"\b(?:Option\.defaultValue|defaultArg)\b"),
    ("String.IsNullOrEmpty",            r"\bString\.IsNullOr(?:Empty|WhiteSpace)\b"),
    ("[<Measure>]",                     r"\[<\s*Measure\s*>\]"),
    ("CE builder members",              r"\bmember\s+(?:this|_|__|\w+)\.(?:Bind|Return|ReturnFrom"
                                        r"|Zero|Combine|Delay|Run|For|While|TryWith|TryFinally"
                                        r"|Using|Yield|YieldFrom|MergeSources|BindReturn)\b"),
    ("printf-family calls",             r"\b" + PRINTF + r"\b"),
    ("printf wrapper declarations",     r"\blet\s+(?:inline\s+)?\w+[^\n=]*=\s*[^\n]*"
                                        r"\b(?:kprintf|ksprintf|Printf\.k\w+)\b"),
    ("if <cond> then <print>",          r"\bif\s+[^\n\"]{1,120}?\bthen\s+" + PRINTF + r"\b"),
    ("if <cond> then <raise>",          r"\bif\s+[^\n\"]{1,120}?\bthen\s+" + RAISE + r"\b"),
    ("record declarations",             r"type\s+[^\n=]*=\s*\{"),
    ("[<Struct>]",                      r"\[<\s*Struct\s*>\]"),
    ("float-op tokens",                 r"(?<![\w.])(?:sqrt|abs|log|exp|sin|cos|tan|floor|ceil"
                                        r"|round|pown|infinity|nan)(?![\w])"),
]

print(f"## {label}")
print(f"files: {len(files)}   lines: {lines}")
for name, pat in ROWS:
    print(f"{len(re.findall(pat, text)):>7}  {name}")
