#!/bin/bash
# #528 frequency count: string.Empty / String.Empty against "" across E38's #354 corpus.
# Clone the corpus with clone.sh first (HEAD of each repo, shallow; SHAs land in results/shas.txt).
#   experiments/E528_StringEmpty/count.sh [corpus-dir] [out-dir]
# Roots are E38_SiteHistogram/run.sh's: the project mutato actually scored per target.
set -u
D=${1:-$HOME/.cache/string-empty/corpus}
HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
OUT=${2:-$HERE/results}
dotnet build "$HERE/counter" -c Release -v q -nologo >/dev/null || exit 1
BIN="dotnet $HERE/counter/bin/Release/net10.0/string-empty-counter.dll"
mkdir -p "$OUT/sites"; rm -f "$OUT"/sites/*
: > "$OUT/shas.txt"
r() { # name root [srcfilter]
  local name="$1" root="$2" src="${3:-}"
  if [ ! -d "$root" ]; then echo "MISSING $name $root"; return; fi
  echo "$name $(git -C "$root" rev-parse --short=9 HEAD 2>/dev/null)" >> "$OUT/shas.txt"
  if [ -n "$src" ]; then $BIN --name "$name" --root "$root" --src "$src" --out "$OUT/sites"
  else $BIN --name "$name" --root "$root" --out "$OUT/sites"; fi
}
r a.Polly.Core            $D/Polly                          /src/Polly.Core/
r a.NSubstitute           $D/NSubstitute                    /src/NSubstitute/
r a.Cake.Core             $D/cake                           /src/Cake.Core/
r a.OpenMcdf              $D/openmcdf                       /OpenMcdf/
r a.Serilog.AspNetCore    $D/serilog-aspnetcore             /src/Serilog.AspNetCore/
r a.Carter                $D/Carter                         /src/Carter/
r a.Alba                  $D/alba                           /src/Alba/
r a.FastEndpoints         $D/FastEndpoints                  /Src/Library/
r a.Swashbuckle.Swagger   $D/Swashbuckle.AspNetCore         /src/Swashbuckle.AspNetCore.Swagger/
r a.Spackle               $D/SpackleNet                     /src/Spackle/
r a.Brighter              $D/Brighter                       /src/Paramore.Brighter/
r a.Splat.Drawing         $D/splat                          /src/Splat.Drawing/
r a.RESPite               $D/StackExchange.Redis            /src/RESPite/
r a.Dekaf                 $D/Dekaf                          /src/Dekaf/
r a.ZLinq                 $D/ZLinq                          /src/ZLinq/
r a.SuperLinq             $D/SuperLinq                      /Source/SuperLinq/
r a.PolyType.Examples     $D/PolyType                       /src/PolyType.Examples/
r a.Shouldly              $D/shouldly                       /src/Shouldly/
r a.LunrCore              $D/lunr-core                      /LunrCore/
r a.Humanizer             $D/humanizer                      /src/Humanizer/
r a.Nerdbank.MessagePack  $D/Nerdbank.MessagePack           /src/Nerdbank.MessagePack/
r a.ParsecSharp           $D/ParsecSharp/ParsecSharp
r a.LocalSqsSnsMessaging  $D/LocalSqsSnsMessaging           /src/LocalSqsSnsMessaging.Shared/
r a.EnumerableAsyncProc   $D/EnumerableAsyncProcessor/EnumerableAsyncProcessor
r a.Funcky                $D/funcky/Funcky
r b.FusionCache           $D/FusionCache                    /src/ZiggyCreatures.FusionCache/
r b.StackExchange.Redis   $D/StackExchange.Redis            /src/StackExchange.Redis/
r b.Octokit               $D/octokit.net/Octokit
r b.OpenTelemetry         $D/opentelemetry-dotnet           /src/OpenTelemetry/
r b.AutoMapper            $D/AutoMapper                     /src/AutoMapper/
r b.Serilog               $D/serilog                        /src/Serilog/
r b.Refit                 $D/refit                          /src/Refit/
r b.FluentValidation      $D/FluentValidation               /src/FluentValidation/
r b.Quartz                $D/quartznet                      /src/Quartz/
r b.MediatR               $D/MediatR                        /src/MediatR/
r b.MassTransit           $D/MassTransit                    /src/MassTransit/
r b.Hangfire.Core         $D/Hangfire                       /src/Hangfire.Core/
r b.MSExtensions          $D/dotnet-extensions              /src/Libraries/
python3 "$HERE/summary.py" "$OUT"
