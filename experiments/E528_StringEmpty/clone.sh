#!/bin/bash
set -u
D=${1:-$HOME/.cache/string-empty/corpus}
c() { local url="$1" dest="$2"
  if [ -d "$D/$dest/.git" ]; then echo "have $dest"; return; fi
  git clone --quiet --filter=blob:none --depth 1 "$url" "$D/$dest" 2>&1 | tail -2; echo "cloned $dest"; }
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
# LocalSqsSnsMessaging has no public upstream: symlink a local clone as corpus/LocalSqsSnsMessaging.
c https://github.com/thomhurst/EnumerableAsyncProcessor EnumerableAsyncProcessor
c https://github.com/polyadic/funcky funcky
c https://github.com/ZiggyCreatures/FusionCache FusionCache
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
echo "== done"
