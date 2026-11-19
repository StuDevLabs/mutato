#!/usr/bin/env bash
S=$HOME/.cache/t3/alc-fresh-worker-spike; B=$S/bin
$B/mrun.sh base-csla csla/csla 600 -- --project CslaRepro.Core/CslaRepro.Core.csproj --tests-project CslaRepro.Tests/CslaRepro.Tests.csproj --recheck
$B/mrun.sh base-lunr lunr 600 -- --project LunrCore/LunrCore.csproj --tests-project LunrCoreTests/LunrCoreTests.csproj -w 8
$B/mrun.sh base-polly polly 600 -- --project src/Polly.Core/Polly.Core.csproj --tests-project test/Polly.Core.Tests/Polly.Core.Tests.csproj --tf net10.0 -w 8
$B/mrun.sh base-kevlar kevlar 1500 -- --project src/Kevlar/Kevlar.csproj --tests-project tests/Kevlar.Tests/Kevlar.Tests.csproj -c Release -w 8
