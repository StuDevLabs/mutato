#!/bin/bash
# Shallow-clone the corpus targets for the #354 site histogram.
set -u
D=/tmp/corpus354
c() {
  local url="$1" dest="$2" ref="${3:-}"
  if [ -d "$D/$dest/.git" ]; then echo "have $dest"; return; fi
  git clone --quiet --filter=blob:none --depth 1 "$url" "$D/$dest" 2>&1 | tail -2
  echo "cloned $dest"
}

# ---- population (a): existing scored corpus (targets not already checked out) ----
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

# ---- population (b): deliberately weighted — options/config/DTO/DI-registration ----
# FusionCache is PINNED to cfe6339 — the commit #343 measured, so the counter's numbers
# are directly comparable to the 21 mutants that ticket reports.
if [ ! -d "$D/FusionCache/.git" ]; then
  git clone --quiet --filter=blob:none --depth 200 https://github.com/ZiggyCreatures/FusionCache "$D/FusionCache"
  git -C "$D/FusionCache" checkout --quiet cfe6339
  echo "cloned FusionCache @ cfe6339"
else
  echo "have FusionCache"
fi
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
