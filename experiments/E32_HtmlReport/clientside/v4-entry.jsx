import { render } from 'preact';
import { useState, useMemo } from 'preact/hooks';

const R = window.REPORT;
const C = { Killed: '#3fca7b', Timeout: '#e5b356', Survived: '#ff6474', NoCoverage: '#8a93a3', Ignored: '#5b6472' };
const KILLED = s => s === 'Killed' || s === 'Timeout';

function counts(ms) {
  let k = 0, s = 0, n = 0;
  for (const m of ms) { if (KILLED(m.status)) k++; else if (m.status === 'Survived') s++; else if (m.status === 'NoCoverage') n++; }
  return { k, s, n, score: k + s ? (100 * k / (k + s)) : 100 };
}

function Meter({ k, s, n }) {
  const t = Math.max(k + s + n, 1);
  return <div style="height:4px;border-radius:2px;background:#1a212c;display:flex;overflow:hidden;margin-top:5px">
    <i style={`width:${100*k/t}%;background:${C.Killed}`}/><i style={`width:${100*s/t}%;background:${C.Survived}`}/><i style={`width:${100*n/t}%;background:${C.NoCoverage}`}/>
  </div>;
}

function App() {
  const files = Object.entries(R.files);
  const [sel, setSel] = useState(null);
  const [filter, setFilter] = useState('');
  const [only, setOnly] = useState(null);           // status filter
  const total = counts(files.flatMap(([, f]) => f.mutants));
  const entry = sel ? R.files[sel] : null;
  const byLine = useMemo(() => {
    if (!entry) return new Map();
    const m = new Map();
    for (const mu of entry.mutants) { if (only && (only === 'Survived' ? mu.status !== 'Survived' : !KILLED(mu.status))) continue;
      (m.get(mu.line) ?? m.set(mu.line, []).get(mu.line)).push(mu); }
    return m;
  }, [sel, only]);

  return <div style="display:grid;grid-template-columns:320px 1fr;height:100vh;font:14px -apple-system,sans-serif;background:#0c0f14;color:#d6dde8">
    <nav style="border-right:1px solid #242d3b;padding:16px;overflow:auto;background:#141922">
      <h2 style="font-size:15px;margin:0 0 4px">🧬 Mutato</h2>
      <div style="font-size:30px;font-weight:750">{total.score.toFixed(1)}% <small style="font-size:12px;color:#7d8898;font-weight:500">covered</small></div>
      <Meter {...total}/>
      <div style="margin:10px 0;display:flex;gap:6px;font-size:11.5px">
        {[['all', null], [`${total.k} killed`, 'Killed'], [`${total.s} survived`, 'Survived']].map(([label, v]) =>
          <button onClick={() => setOnly(v)} style={`cursor:pointer;border-radius:14px;padding:2px 10px;border:1px solid #242d3b;background:${only===v?'#242d3b':'#1a212c'};color:${v==='Survived'?C.Survived:v==='Killed'?C.Killed:'#d6dde8'}`}>{label}</button>)}
      </div>
      <input placeholder="filter files…" value={filter} onInput={e => setFilter(e.target.value)}
        style="width:100%;box-sizing:border-box;margin-bottom:8px;padding:6px 9px;background:#1a212c;border:1px solid #242d3b;color:inherit;border-radius:6px"/>
      <div onClick={() => setSel(null)} style={`padding:6px 10px;border-radius:6px;cursor:pointer;background:${!sel?'#1a212c':''}`}>▦ Summary</div>
      {files.filter(([p]) => p.toLowerCase().includes(filter.toLowerCase())).map(([p, f]) => {
        const c = counts(f.mutants);
        return <div key={p} onClick={() => setSel(p)} style={`padding:6px 10px;border-radius:6px;cursor:pointer;background:${sel===p?'#1a212c':''}`}>
          <div style="display:flex;justify-content:space-between;font-size:12.5px;font-family:ui-monospace,monospace"><span>{p.split('/').pop()}</span><span style="color:#7d8898">{c.score.toFixed(0)}%</span></div>
          <Meter {...c}/>
        </div>;
      })}
    </nav>
    <main style="overflow:auto;padding:24px 30px">
      {!entry ? <table style="border-collapse:collapse;width:100%;font-size:13px">
          <tr style="color:#7d8898;text-align:left"><th style="padding:8px">File</th><th>Score</th><th>Killed</th><th>Survived</th><th>No cov.</th></tr>
          {files.map(([p, f]) => { const c = counts(f.mutants);
            return <tr style="border-top:1px solid #242d3b"><td style="padding:8px;font-family:ui-monospace,monospace;font-size:12.5px;color:#7aa2ff;cursor:pointer" onClick={() => setSel(p)}>{p.split('/').slice(-2).join('/')}</td><td>{c.score.toFixed(1)}%</td><td>{c.k}</td><td>{c.s}</td><td>{c.n}</td></tr>; })}
        </table>
      : <div style="background:#141922;border:1px solid #242d3b;border-radius:10px;font:12.5px/1.6 ui-monospace,Menlo,monospace;overflow-x:auto;padding:8px 0">
          {entry.lines.map((html, i) => {
            const ms = byLine.get(i + 1);
            return <>
              <div style={`display:flex;white-space:pre;${ms?.some(m => m.status==='Survived') ? 'background:rgba(255,100,116,.07)' : ''}`}>
                <span style="width:48px;flex:none;text-align:right;padding-right:14px;color:#465064;user-select:none">{i + 1}</span>
                <span dangerouslySetInnerHTML={{ __html: html || ' ' }}/>
              </div>
              {ms && <div style="margin:2px 0 6px 62px;display:flex;gap:6px;flex-wrap:wrap">
                {ms.map(m => <span style={`font-size:11px;padding:1px 9px;border-radius:11px;background:#1a212c;border:1px solid ${C[m.status]};color:${C[m.status]}`}>{KILLED(m.status) ? '✓' : m.status === 'Survived' ? '⚠' : '·'} {m.mutator} {m.description} — {m.status}</span>)}
              </div>}
            </>;
          })}
        </div>}
    </main>
  </div>;
}
render(<App/>, document.getElementById('r'));
