#!/bin/bash
# Count ++/-- sites by shape over the #354 corpus (clone.sh first). Roots copied from
# experiments/E38_SiteHistogram/run.sh: the project mutato scored for each target.
set -u
D=${CORPUS_DIR:-$HOME/.cache/e527/corpus}
HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
BIN=${BIN:-$HOME/.cache/e527/incr-bin}
OUT=${OUT:-$HOME/.cache/e527/out}
dotnet build "$HERE" -c Release -o "$BIN" >/dev/null || exit 1
rm -rf "$OUT"; mkdir -p "$OUT"
echo "target,files,lines,stmt,forInc,forInit,lambda,index,cond,assign,arg,ret,arrow,other" > "$OUT/summary.csv"
r() { # name root [srcfilter]
  local name="$1" root="$2" src="${3:-}"
  [ -d "$root" ] || { echo "MISSING $name $root" >&2; return; }
  "$BIN/incr-sites" --name "$name" --root "$root" ${src:+--src "$src"} --out "$OUT" >> "$OUT/summary.csv"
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
cp "$D/shas.tsv" "$OUT/shas.tsv" 2>/dev/null
echo "== done: $OUT/summary.csv"
