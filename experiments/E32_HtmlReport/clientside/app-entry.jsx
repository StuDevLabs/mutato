import { useState, useMemo } from 'react';
import { createRoot } from 'react-dom/client';
import { File } from '@pierre/diffs/react';

const REPORT = window.REPORT;
const COLORS = { Killed: '#3fca7b', Timeout: '#e5b356', Survived: '#ff6474', NoCoverage: '#8a93a3', Ignored: '#5b6472' };

function App() {
  const files = Object.entries(REPORT.files);
  const [sel, setSel] = useState(files[0][0]);
  const [filter, setFilter] = useState('');
  const entry = REPORT.files[sel];
  const annotations = useMemo(() => {
    const byLine = new Map();
    for (const m of entry.mutants) {
      if (!byLine.has(m.location.start.line)) byLine.set(m.location.start.line, []);
      byLine.get(m.location.start.line).push(m);
    }
    return [...byLine.entries()].map(([lineNumber, ms]) => ({ lineNumber, side: 'additions', metadata: ms }));
  }, [sel]);

  return (
    <div style={{ display: 'grid', gridTemplateColumns: '300px 1fr', height: '100vh', fontFamily: 'sans-serif', background: '#101418', color: '#d6dde8' }}>
      <div style={{ borderRight: '1px solid #242d3b', padding: 16, overflow: 'auto' }}>
        <h2 style={{ fontSize: 15 }}>🧬 Mutato <span style={{ opacity: .5 }}>· @pierre/diffs demo</span></h2>
        <input placeholder="filter…" value={filter} onChange={e => setFilter(e.target.value)}
          style={{ width: '100%', margin: '8px 0', padding: 6, background: '#1a212c', border: '1px solid #242d3b', color: 'inherit', borderRadius: 6 }} />
        {files.filter(([p]) => p.toLowerCase().includes(filter.toLowerCase())).map(([p, f]) => {
          const s = f.mutants.filter(m => m.status === 'Survived').length;
          return (
            <div key={p} onClick={() => setSel(p)}
              style={{ padding: '7px 10px', borderRadius: 6, cursor: 'pointer', background: sel === p ? '#1a212c' : 'transparent', fontSize: 13 }}>
              {p.split('/').pop()} <span style={{ float: 'right', color: s ? COLORS.Survived : COLORS.Killed }}>{s ? `${s} ⚠` : '✓'}</span>
            </div>
          );
        })}
      </div>
      <div style={{ overflow: 'auto', padding: 20 }}>
        <File
          file={{ name: sel.split('/').pop(), contents: entry.source, lang: 'csharp' }}
          options={{ theme: 'pierre-dark', overflow: 'wrap' }}
          lineAnnotations={annotations}
          renderAnnotation={(a) => (
            <div style={{ margin: '4px 0 4px 60px', display: 'flex', gap: 8, flexWrap: 'wrap' }}>
              {a.metadata.map(m => (
                <span key={m.id} style={{ fontSize: 11.5, fontFamily: 'monospace', padding: '2px 10px', borderRadius: 12, background: '#1a212c', border: `1px solid ${COLORS[m.status] ?? '#888'}`, color: COLORS[m.status] ?? '#ccc' }}>
                  {m.status === 'Survived' ? '⚠' : m.status === 'Killed' ? '✓' : '·'} {m.mutatorName} {m.description} — {m.status}
                </span>
              ))}
            </div>
          )}
        />
      </div>
    </div>
  );
}
createRoot(document.getElementById('r')).render(<App />);
