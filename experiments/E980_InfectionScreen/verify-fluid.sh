#!/usr/bin/env bash
# Plain run (no screen) of the Fluid files whose never-infected mutants were killed, with a generous budget.
W=$HOME/.cache/infection-screen-spike; M=$(cat $W/tool-path); out=$W/runs; label=fluid-verify-${1:-1}
cd $W/clones/fluid || exit 1
export DOTNET_CLI_TELEMETRY_OPTOUT=1; unset MUTATO_SCREEN MUTATO_SCREEN_DUMP
flock -o $HOME/.cache/perf-timing.lock bash -c "echo '## $label start='\$(date -Is) > $out/$label.log; $M --plain --no-history --timeout 60 -w 4 --json $out/$label.json \
  --files '**/BufferFluidOutput.cs,**/FluidTemplateExtensions.String.cs,**/StringLiteralParser.cs,**/IdentifierParser.cs,**/TemplateLoader.cs' \
  --exclude-test-class '*SourceGenerationTests,*SourceGeneratorTests,*MemberAccessorGeneratorTests,Fluid.Tests.ForLoopUsageTests,Fluid.Tests.FilterExpressionTests' >> $out/$label.log 2>&1; echo \"## exit \$?\" >> $out/$label.log"
