import { render } from 'preact';
import { useState, useMemo, useRef, useEffect } from 'preact/hooks';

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

// Compose the displayed line list: original lines, except where a mutant is
// toggled on — there its prehighlighted mutated lines are substituted.
function compose(entry, active) {
  const out = [];
  for (let i = 1; i <= entry.lines.length; i++) {
    const act = active.get(i);
    const m = act && entry.mutants.find(x => x.id === act);
    if (m?.mutatedLines) {
      m.mutatedLines.forEach((html, j) => out.push({ html, no: j === 0 ? i : '·', mut: m }));
      i = m.endLine;                    // skip the original lines the span covered
    } else {
      out.push({ html: entry.lines[i - 1], no: i });
    }
  }
  return out;
}

function App() {
  const files = Object.entries(R.files);
  const [sel, setSel] = useState(null);
  const [filter, setFilter] = useState('');
  const [only, setOnly] = useState(null);
  const [active, setActive] = useState(new Map());   // `${file}|${line}` -> mutant id
  const codeRef = useRef(null);
  const total = counts(files.flatMap(([, f]) => f.mutants));
  const entry = sel ? R.files[sel] : null;

  const fileActive = useMemo(() => {
    const m = new Map();
    for (const [k, v] of active) { const i = k.lastIndexOf('|'); if (k.slice(0, i) === sel) m.set(+k.slice(i + 1), v); }
    return m;
  }, [active, sel]);

  const lines = useMemo(() => entry ? compose(entry, fileActive) : [], [entry, fileActive]);
  const survLines = useMemo(() => new Set(entry?.mutants.filter(m => m.status === 'Survived').map(m => m.line)), [entry]);

  function toggle(line, id) {
    const key = `${sel}|${line}`;
    setActive(prev => {
      const next = new Map(prev);
      if (next.get(key) === id) next.delete(key); else next.set(key, id);   // radio per line group
      return next;
    });
  }
  // Indicators live inside prehighlighted innerHTML → event delegation.
  function onCodeClick(e) {
    const btn = e.target.closest('button[data-m]');
    if (btn) toggle(+btn.dataset.line, btn.dataset.m);
  }
  // Mark the active indicator post-render (innerHTML content, not vdom).
  useEffect(() => {
    codeRef.current?.querySelectorAll('button.mi').forEach(b =>
      b.classList.toggle('on', fileActive.get(+b.dataset.line) === b.dataset.m));
  }, [lines]);

  return <div class={only ? `only-${only}` : ''} style="display:grid;grid-template-columns:320px 1fr;height:100vh;font:14px -apple-system,sans-serif;background:#0c0f14;color:#d6dde8">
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
      : <div ref={codeRef} onClick={onCodeClick} style="background:#141922;border:1px solid #242d3b;border-radius:10px;font:12.5px/1.6 ui-monospace,Menlo,monospace;overflow-x:auto;padding:8px 0">
          {lines.map(l => {
            const group = l.mut ? entry.mutants.filter(x => x.line === l.mut.line) : null;
            return <>
              <div style={`display:flex;white-space:pre;${l.mut ? 'background:rgba(122,162,255,.08)' : survLines.has(l.no) ? 'background:rgba(255,100,116,.06)' : ''}`}>
                <span style="width:48px;flex:none;text-align:right;padding-right:14px;color:#465064;user-select:none">{l.no}</span>
                <span dangerouslySetInnerHTML={{ __html: l.html || ' ' }}/>
              </div>
              {l.mut && l.no !== '·' && <div style="margin:3px 0 7px 62px;display:flex;gap:6px;flex-wrap:wrap;align-items:center">
                {group.map(m => {
                  const on = m.id === l.mut.id;
                  return <button onClick={() => toggle(m.line, m.id)}
                    style={`cursor:pointer;font-size:11px;font-family:ui-monospace,monospace;padding:1px 9px;border-radius:11px;background:${on?'#242d3b':'#1a212c'};border:1px solid ${C[m.status]};color:${C[m.status]};opacity:${on?1:.55}`}>
                    {KILLED(m.status) ? '✓' : m.status === 'Survived' ? '⚠' : '·'} {m.mutator} {m.description} — {m.status}{m.tests ? ` · ${m.tests} tests` : ''}
                  </button>; })}
                <button onClick={() => toggle(l.mut.line, l.mut.id)}
                  style="cursor:pointer;font-size:11px;padding:1px 9px;border-radius:11px;background:#1a212c;border:1px solid #465064;color:#7d8898">revert</button>
              </div>}
            </>; })}
        </div>}
    </main>
  </div>;
}
render(<App/>, document.getElementById('r'));
