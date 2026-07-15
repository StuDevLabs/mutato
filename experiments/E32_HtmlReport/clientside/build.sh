#!/bin/sh
# Rebuild the client-side spike variants (run from this directory).
# npm i esbuild @pierre/diffs react react-dom preact  — then:
DIR=$(cd "$(dirname "$0")" && pwd)
# v3: @pierre/diffs + preact/compat, csharp-only shiki + 2 themes via alias shims
npx esbuild "$DIR/app-entry.jsx" --bundle --minify --format=esm --jsx=automatic --jsx-import-source=preact \
  --outfile=app-preact.js \
  "--alias:shiki=$DIR/shim" "--alias:@pierre/theming/themes=$DIR/shim-theming/themes.js" \
  "--alias:react=preact/compat" "--alias:react-dom/client=preact/compat/client" \
  "--alias:react-dom=preact/compat" "--alias:react/jsx-runtime=preact/jsx-runtime"
# v4: preact + Roslyn-prehighlighted payload (report-gen.cs with a .json output path)
npx esbuild "$DIR/v4-entry.jsx" --bundle --minify --format=esm --jsx=automatic --jsx-import-source=preact --outfile=v4.js
