#!/bin/bash
# Clone the #354 corpus (experiments/E38_SiteHistogram/run.sh roots) for the #527 count.
# #354 counted at HEAD on 2026-08-24, from clones in /tmp that are gone, so each target is
# checked out at its last commit on or before that day; FusionCache stays at cfe6339.
# The resolved SHAs land in $D/shas.tsv.
set -u
D=${CORPUS_DIR:-$HOME/.cache/e527/corpus}
mkdir -p "$D"
: > "$D/shas.tsv.new"
c() { # url dest [sha]
  local url="$1" dest="$2" pin="${3:-}"
  if [ ! -d "$D/$dest/.git" ]; then
    git clone --quiet --filter=blob:none --no-checkout --shallow-since=2026-03-01 "$url" "$D/$dest" 2>/dev/null \
      || git clone --quiet --filter=blob:none --no-checkout --depth 200 "$url" "$D/$dest" || { echo "FAIL $dest"; return; }
  fi
  local sha="$pin"
  [ -z "$sha" ] && sha=$(git -C "$D/$dest" rev-list -1 --before=2026-08-24T23:59:59Z HEAD)
  [ -z "$sha" ] && { git -C "$D/$dest" fetch --quiet --unshallow; sha=$(git -C "$D/$dest" rev-list -1 --before=2026-08-24T23:59:59Z HEAD); }
  git -C "$D/$dest" cat-file -e "$sha^{commit}" 2>/dev/null || git -C "$D/$dest" fetch --quiet --unshallow
  git -C "$D/$dest" checkout --quiet "$sha" && printf '%s\t%s\t%s\n' "$dest" "$sha" "$url" >> "$D/shas.tsv.new"
  echo "ok $dest $sha"
}
# population (a)
c https://github.com/thomhurst/Dekaf Dekaf
c https://github.com/App-vNext/Polly Polly
c https://github.com/nsubstitute/NSubstitute NSubstitute
c https://github.com/cake-build/cake cake
c https://github.com/ironfede/openmcdf openmcdf
c https://github.com/serilog/serilog-aspnetcore serilog-aspnetcore
c https://github.com/CarterCommunity/Carter Carter
c https://github.com/JasperFx/alba alba
c https://github.com/FastEndpoints/FastEndpoints FastEndpoints
c https://github.com/domaindrivendev/Swashbuckle.AspNetCore Swashbuckle.AspNetCore
c https://github.com/JasonBock/SpackleNet SpackleNet
c https://github.com/BrighterCommand/Brighter Brighter
c https://github.com/reactiveui/splat splat
c https://github.com/Cysharp/ZLinq ZLinq
c https://github.com/viceroypenguin/SuperLinq SuperLinq
c https://github.com/eiriktsarpalis/PolyType PolyType
c https://github.com/shouldly/shouldly shouldly
c https://github.com/bleroy/lunr-core lunr-core
c https://github.com/Humanizr/Humanizer humanizer
c https://github.com/AArnott/Nerdbank.MessagePack Nerdbank.MessagePack
c https://github.com/acple/ParsecSharp ParsecSharp
c https://github.com/justeattakeaway/LocalSqsSnsMessaging LocalSqsSnsMessaging
c https://github.com/thomhurst/EnumerableAsyncProcessor EnumerableAsyncProcessor
c https://github.com/polyadic/funcky funcky
# population (b)
c https://github.com/ZiggyCreatures/FusionCache FusionCache cfe6339
c https://github.com/StackExchange/StackExchange.Redis StackExchange.Redis
c https://github.com/octokit/octokit.net octokit.net
c https://github.com/open-telemetry/opentelemetry-dotnet opentelemetry-dotnet
c https://github.com/AutoMapper/AutoMapper AutoMapper
c https://github.com/serilog/serilog serilog
c https://github.com/reactiveui/refit refit
c https://github.com/FluentValidation/FluentValidation FluentValidation
c https://github.com/quartznet/quartznet quartznet
c https://github.com/jbogard/MediatR MediatR
c https://github.com/MassTransit/MassTransit MassTransit
c https://github.com/HangfireIO/Hangfire Hangfire
c https://github.com/dotnet/extensions dotnet-extensions
mv "$D/shas.tsv.new" "$D/shas.tsv"
echo "== done"
