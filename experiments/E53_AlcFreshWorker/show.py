import json,sys
for l in open(sys.argv[1]):
  d=json.loads(l)
  if d['kind']=='unload': print('  unload',d['iter'],d['unloaded'],d['gcs'],'%.0fms'%d['ms'],'pending',d['pendingAlive'],'rss %.0f heap %.0f'%(d['rssMb'],d['heapMb']), 'es',d['probe']['eventSources'],'meters',d['probe']['meters'],d['probe']['dupMeters'],'thr',d['probe']['threads'],'env',d['probe']['envChanged'],'h',d['probe']['collectibleHandlers'],'con',d['probe']['consoleOut'])
  elif d['kind'] in('cost','list','cold') and 'createMs' not in d: print(d)
  elif d['kind'] in('cost','list','cold'): print(d['kind'],d['iter'],'id',d['id'],'create %.0f/%.0f first %.0f/%.0f steady %.0f/%.0f ran %d fail %d/%d'%(d['createMs'],d['createCpu'],d['firstMs'],d['firstCpu'],d['steadyMs'],d['steadyCpu'],d['ran'],d['failed'],d['steadyFailed']), d['verdict'], d['error'] or '', (d['killer'] or '')[-60:])
  else: print(d)
