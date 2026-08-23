#!/bin/bash
set -u
D=${CORPUS_DIR:-/tmp/corpus354}
# Eleven population-(a) targets were already checked out as sibling workspaces rather than
# cloned by clone.sh; point W at wherever they live.
W=${WORKSPACES_DIR:-$HOME/conductor/workspaces/mutation-testing-play}
HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
BIN="dotnet run --project $HERE -c Release --no-build --"
OUT=$D/out
rm -rf "$OUT"; mkdir -p "$OUT"

r() { # name root [srcfilter]
  local name="$1" root="$2" src="${3:-}"
  if [ ! -d "$root" ]; then echo "MISSING $name $root"; return; fi
  if [ -n "$src" ]; then
    $BIN --name "$name" --root "$root" --src "$src" --out "$OUT"
  else
    $BIN --name "$name" --root "$root" --out "$OUT"
  fi
}

# Roots are the project mutato ACTUALLY scored, per docs/REALWORLD-*.md — not the repo's
# flagship project. Swashbuckle scored .Swagger (not .SwaggerGen), PolyType scored
# PolyType.Examples (not PolyType), Splat scored Splat.Drawing (not Splat).
echo "### population (a) — existing scored corpus"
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
r a.ZLinq                 $W/ZLinq                          /src/ZLinq/
r a.SuperLinq             $W/SuperLinq                      /Source/SuperLinq/
r a.PolyType.Examples     $W/PolyType                       /src/PolyType.Examples/
r a.Shouldly              $W/shouldly                       /src/Shouldly/
r a.LunrCore              $W/lunr-core                      /LunrCore/
r a.Humanizer             $W/humanizer                      /src/Humanizer/
r a.Nerdbank.MessagePack  $W/Nerdbank.MessagePack           /src/Nerdbank.MessagePack/
r a.ParsecSharp           $W/ParsecSharp/ParsecSharp
r a.LocalSqsSnsMessaging  $W/LocalSqsSnsMessaging           /src/LocalSqsSnsMessaging.Shared/
r a.EnumerableAsyncProc   $W/EnumerableAsyncProcessor-mut/EnumerableAsyncProcessor
r a.Funcky                $W/funcky/Funcky

echo "### population (b) — weighted: options / config / DTO / DI registration"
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
echo "== done"
