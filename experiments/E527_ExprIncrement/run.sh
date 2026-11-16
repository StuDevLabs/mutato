#!/bin/bash
# The #527 measurement: --expression-increments at the gated commit, on Dekaf's protocol scope
# (the motivating case), the OpenTelemetry SDK (buffer-cursor writes), LunrCore and Shouldly
# (for-incrementor heavy), with Cake.Core held out. -w 2 because another batch shared the box.
# Raw output: ~/.cache/corpus-ab/e527/<target>/; the copies kept here are under out/.
job run e527 --mem 8G -- scripts/corpus-ab/batch.sh --force ~/.cache/corpus-ab/e527 \
  dekaf-protocol,lunr,otel-sdk,shouldly,cake --at 1fd0ed8 --expression-increments -- -w 2
