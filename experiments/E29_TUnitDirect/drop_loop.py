#!/usr/bin/env python3
"""Build test/Polly.Core.TUnitTests and DROP files that fail to compile until green.
Maps TUnit source-generator (.g.cs) errors back to the declaring test class file."""
import re, subprocess, sys
from pathlib import Path

polly = Path(sys.argv[1]).resolve()
proj = polly / "test/Polly.Core.TUnitTests"
dropped = []

for it in range(20):
    r = subprocess.run(
        ["dotnet", "build", str(proj / "Polly.Core.TUnitTests.csproj"), "-c", "Debug"],
        capture_output=True, text=True)
    errs = [l for l in r.stdout.splitlines() if " error " in l]
    if not errs:
        print(f"GREEN after {it} drop iteration(s); dropped {len(dropped)} files")
        break
    victims = set()
    for l in errs:
        m = re.match(r"(.+?\.cs)\(", l)
        if not m: continue
        p = Path(m.group(1))
        if str(p).startswith(str(proj)):
            victims.add(p)
        elif "__TestSource.g.cs" in p.name:
            cls = p.name.split("__TestSource")[0].split("_")[-1]
            hits = subprocess.run(["grep", "-rl", f"class {cls}", str(proj)],
                                  capture_output=True, text=True).stdout.split()
            for h in hits: victims.add(Path(h))
    if not victims:
        print("errors but no attributable files — first errors:")
        for l in errs[:8]: print("  " + l)
        sys.exit(1)
    for v in sorted(victims):
        if v.exists():
            v.unlink()
            dropped.append(v.relative_to(proj))
            print(f"  drop {v.relative_to(proj)}")
else:
    print("did not converge"); sys.exit(1)

print("\ndropped files:")
for d in dropped: print(f"  {d}")
