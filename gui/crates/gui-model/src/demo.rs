//! A synthetic run, as feed lines: build, catalog, coverage pass, then eight warm lanes and two cold slots working
//! through the mutants with plausible timings and verdicts. It exists to stress the map (`--demo 20000`) and
//! to show the window without running mutato; nothing in it is a real verdict.

use std::collections::HashMap;

use crate::feed::{ColdState, Event, FileEntry, Line, MutantEntry, PhaseState, Route, Status, Verdict, WarmState};

const LANES: u32 = 8;
const COLD_SLOTS: usize = 2;

struct Rng(u64);

impl Rng {
    fn next(&mut self) -> f64 {
        self.0 = self.0.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
        (self.0 >> 11) as f64 / (1u64 << 53) as f64
    }

    fn below(&mut self, n: usize) -> usize {
        (self.next() * n as f64) as usize % n.max(1)
    }
}

const DIRS: &[&str] = &[
    "",
    "Retry/",
    "CircuitBreaker/",
    "CircuitBreaker/Health/",
    "Hedging/",
    "Hedging/Controller/",
    "Timeout/",
    "Fallback/",
    "Registry/",
    "Telemetry/",
    "Utils/",
    "Utils/Pipeline/",
    "Simmy/",
];
const STEMS: &[&str] = &[
    "Strategy",
    "Controller",
    "Options",
    "Helper",
    "Context",
    "Pool",
    "Metrics",
    "Registry",
    "Pipeline",
    "Generator",
    "Arguments",
    "Validator",
    "Builder",
    "Component",
    "Telemetry",
];
const PREFIXES: &[&str] = &[
    "Retry",
    "Circuit",
    "Hedging",
    "Timeout",
    "Fallback",
    "Resilience",
    "Outcome",
    "Execution",
    "Rolling",
    "Chaos",
    "Rate",
    "Health",
];
/// A line of code, the part of it a mutant changes, its operator and the replacement.
const TEMPLATES: &[(&str, &str, &str, &str)] = &[
    ("if (count > 0)", ">", "Relational", ">="),
    ("return value && other;", "&&", "Logical", "||"),
    ("_total += delta;", "+=", "Assignment", "-="),
    ("Guard.NotNull(options);", "Guard.NotNull(options);", "Statement", ""),
    ("var ok = !_disposed;", "!_disposed", "Negation", "_disposed"),
    ("return true;", "true", "Boolean", "false"),
    ("_index++;", "++", "Increment", "--"),
    ("var name = string.Empty;", "string.Empty", "String", "\"Stryker was here!\""),
    ("if (state == CircuitState.Open)", "==", "Equality", "!="),
    ("var ratio = failures / (double)total;", "/", "Arithmetic", "*"),
    ("return attempts >= MaxAttempts;", ">=", "Relational", ">"),
    ("return x ?? DefaultValue;", "x ?? DefaultValue", "Null coalescing", "x"),
];
const TESTS: &[&str] = &[
    "Execute_EnsureOutcome",
    "ShouldRespectCancellation",
    "Ctor_Ok",
    "Dispose_Twice_Ok",
    "OnHalfOpen_Called",
    "Validate_Throws",
    "GetOrAdd_Ok",
    "MaxAttempts_Respected",
];

struct Planned {
    id: i64,
    file: String,
    status: Status,
    cold: bool,
}

/// The whole synthetic run for `n` mutants, in time order.
pub fn run(n: usize) -> Vec<Line> {
    let mut rng = Rng(0x5eed_1234_abcd);
    let mut out: Vec<Line> = Vec::new();
    let mut at = |ms: f64, event: Event| out.push(Line { ms, event });

    at(
        0.0,
        Event::Hello {
            schema: 1,
            version: Some("demo".into()),
            title: Some(format!("demo run · {n} mutants")),
            lanes: LANES,
            cold_slots: COLD_SLOTS as u32,
        },
    );
    at(5.0, Event::Phase { name: "build".into(), state: PhaseState::Start, detail: None });
    for p in 0..=7u32 {
        at(
            200.0 + p as f64 * 380.0,
            Event::Build {
                done: p,
                total: 7,
                project: Some(["Polly.Core", "Polly.Testing", "Polly.Core.Tests"][p as usize % 3].into()),
            },
        );
    }
    at(
        3000.0,
        Event::Phase { name: "build".into(), state: PhaseState::Done, detail: Some("7 projects · 3.0s".into()) },
    );
    at(3010.0, Event::Phase { name: "host".into(), state: PhaseState::Done, detail: Some("MTP · xunit v3".into()) });

    // Catalog: files of 3–60 mutants until there are n.
    let mut files = Vec::new();
    let mut mutants = Vec::new();
    let mut planned = Vec::new();
    let mut id = 1000i64;
    while (mutants.len()) < n {
        let k = (3 + rng.below(58)).min(n - mutants.len());
        let dir = DIRS[rng.below(DIRS.len())];
        let name = format!(
            "{}{}{}.cs",
            PREFIXES[rng.below(PREFIXES.len())],
            STEMS[rng.below(STEMS.len())],
            if files.len() >= 60 { format!("{}", files.len()) } else { String::new() }
        );
        let class = name.trim_end_matches(".cs").to_string();
        let mut lines = vec![
            format!(
                "namespace Polly{};",
                dir.trim_end_matches('/').replace('/', ".").chars().fold(String::new(), |mut s, c| {
                    if s.is_empty() && !dir.is_empty() {
                        s.push('.');
                    }
                    s.push(c);
                    s
                })
            ),
            String::new(),
            format!("internal sealed class {class}"),
            "{".to_string(),
        ];
        let file_index = files.len() as i64;
        for j in 0..k {
            if j % 4 == 0 {
                if j > 0 {
                    lines.push("    }".into());
                    lines.push(String::new());
                }
                lines.push(format!("    public bool Member{}(int count, bool value, bool other)", j / 4 + 1));
                lines.push("    {".into());
            }
            let (code, find, op, repl) = TEMPLATES[rng.below(TEMPLATES.len())];
            lines.push(format!("        {code}"));
            let col = 8 + code.find(find).unwrap() as u32 + 1;
            let r = rng.next();
            let status = if r < 0.70 {
                Status::Killed
            } else if r < 0.85 {
                Status::Survived
            } else if r < 0.90 {
                Status::Timeout
            } else if r < 0.97 {
                Status::NoCoverage
            } else {
                Status::CompileError
            };
            let cold = rng.next() < 0.03 && status != Status::NoCoverage;
            mutants.push(MutantEntry {
                id,
                file: file_index,
                span: Some([lines.len() as u32, col, lines.len() as u32, col + find.len() as u32]),
                op: op.into(),
                symbol: format!("{find}  ->  {repl}"),
                replacement: Some(repl.into()),
                route: if cold { Route::Cold } else { Route::Warm },
                data: false,
                location: None,
            });
            planned.push(Planned { id, file: class.clone(), status, cold });
            id += 1;
        }
        lines.push("    }".into());
        lines.push("}".into());
        files.push(FileEntry {
            path: format!("src/Polly.Core/{dir}{name}"),
            lang: "csharp".into(),
            text: lines.join("\n") + "\n",
        });
    }
    at(3200.0, Event::Catalog { root: "/demo".into(), files, mutants });
    at(3201.0, Event::Phase { name: "mutants".into(), state: PhaseState::Done, detail: Some(format!("{n} mutants")) });

    // Coverage pass.
    at(3300.0, Event::Phase { name: "coverage".into(), state: PhaseState::Start, detail: None });
    for step in 0..=20u64 {
        at(3300.0 + step as f64 * 100.0, Event::Coverage { done: step * 60, total: 1200 });
    }
    let uncovered: Vec<i64> = planned.iter().filter(|p| p.status == Status::NoCoverage).map(|p| p.id).collect();
    let covering: HashMap<String, u32> = planned
        .iter()
        .filter(|p| p.status != Status::NoCoverage)
        .map(|p| (p.id.to_string(), 1 + (p.id % 23) as u32))
        .collect();
    at(5300.0, Event::Covered { uncovered, covering });
    at(5300.0, Event::Baseline { green: true, passed: 1200, failed: 0, cases: 1200 });
    at(
        5301.0,
        Event::Phase { name: "coverage".into(), state: PhaseState::Done, detail: Some("1,200 tests · 2.0s".into()) },
    );
    at(5310.0, Event::Phase { name: "recheck".into(), state: PhaseState::Start, detail: None });
    at(5900.0, Event::Phase { name: "recheck".into(), state: PhaseState::Done, detail: Some("clean".into()) });

    // Sweep: lanes take the warm queue in shuffled order, cold slots the cold mutants.
    let mut warm: Vec<usize> =
        (0..planned.len()).filter(|&i| !planned[i].cold && planned[i].status != Status::NoCoverage).collect();
    for i in (1..warm.len()).rev() {
        let j = rng.below(i + 1);
        warm.swap(i, j);
    }
    let cold: Vec<usize> = (0..planned.len()).filter(|&i| planned[i].cold).collect();
    let start = 6000.0;
    at(
        start,
        Event::Phase {
            name: "sweep".into(),
            state: PhaseState::Start,
            detail: Some(format!("{LANES} warm · {COLD_SLOTS} cold")),
        },
    );
    at(
        start,
        Event::Sweep {
            warm: warm.len() as u64,
            no_coverage: (planned.len() - warm.len() - cold.len()) as u64,
            cold: cold.len() as u64,
            cold_hard_kill_ms: Some(60000.0),
        },
    );
    let mut lane_free = vec![start; LANES as usize];
    let mut ends = Vec::new();
    for &i in &warm {
        let lane = (0..LANES as usize).min_by(|&a, &b| lane_free[a].total_cmp(&lane_free[b])).unwrap();
        let t0 = lane_free[lane];
        let p = &planned[i];
        let dur = match p.status {
            Status::Timeout => 1400.0 + rng.next() * 600.0,
            Status::Survived => 250.0 + rng.next() * 900.0,
            _ => 60.0 + rng.next() * 450.0,
        };
        at(
            t0,
            Event::Warm {
                lane: lane as u32,
                id: p.id,
                state: WarmState::Start,
                status: None,
                coop: false,
                hard: false,
            },
        );
        let hard = p.status == Status::Timeout && rng.next() < 0.3;
        at(
            t0 + dur,
            Event::Warm {
                lane: lane as u32,
                id: p.id,
                state: WarmState::Done,
                status: Some(p.status),
                coop: p.status == Status::Timeout && !hard,
                hard,
            },
        );
        let mut free = t0 + dur + 5.0;
        if hard {
            at(t0 + dur + 1.0, Event::Respawn { lane: lane as u32 });
            at(
                t0 + dur + 1.0,
                Event::Note {
                    text: format!("  lane {}: hard kill on #{} ({}) — respawning worker", lane + 1, p.id, p.file),
                    warn: true,
                },
            );
            free += 900.0;
        }
        lane_free[lane] = free;
        ends.push(free);
    }
    let mut slot_free = [start + 1500.0; COLD_SLOTS];
    for &i in &cold {
        let s = if slot_free[0] <= slot_free[1] { 0 } else { 1 };
        let t0 = slot_free[s];
        let p = &planned[i];
        at(t0, Event::Cold { id: p.id, state: ColdState::Start, status: None });
        at(t0 + 400.0, Event::Cold { id: p.id, state: ColdState::Suite, status: None });
        let dur = 1800.0 + rng.next() * 1800.0;
        at(t0 + dur, Event::Cold { id: p.id, state: ColdState::Done, status: Some(p.status) });
        slot_free[s] = t0 + dur + 10.0;
        ends.push(slot_free[s]);
    }
    let end = ends.iter().copied().fold(start, f64::max);
    let mut t = start + 1000.0;
    while t < end {
        at(t, Event::Eta { left_ms: end - t });
        t += 1000.0;
    }
    at(end, Event::Phase { name: "sweep".into(), state: PhaseState::Done, detail: None });
    at(
        end + 10.0,
        Event::Phase { name: "report".into(), state: PhaseState::Done, detail: Some("html report written".into()) },
    );
    let verdicts = planned
        .iter()
        .map(|p| Verdict {
            id: p.id,
            status: p.status,
            killed_by: (p.status == Status::Killed)
                .then(|| format!("{}Tests.{}", p.file, TESTS[(p.id as usize) % TESTS.len()])),
            detail: (p.status == Status::Killed)
                .then(|| "Assert.Equal() Failure: Values differ\nExpected: 3\nActual:   2".to_string()),
            ..Verdict::default()
        })
        .collect::<Vec<_>>();
    let count = |s: Status| planned.iter().filter(|p| p.status == s).count() as u64;
    let (k, s, to, nc) =
        (count(Status::Killed), count(Status::Survived), count(Status::Timeout), count(Status::NoCoverage));
    at(end + 20.0, Event::Verdicts { mutants: verdicts });
    at(
        end + 21.0,
        Event::Summary {
            score: Some((k + to) as f64 * 100.0 / (k + to + s + nc).max(1) as f64),
            killed: k,
            survived: s,
            timeout: to,
            no_coverage: nc,
            compile_error: count(Status::CompileError),
            pending: 0,
        },
    );
    at(end + 22.0, Event::Note { text: format!("mutato: {} mutants scored", planned.len()), warn: false });
    at(end + 30.0, Event::End { exit_code: 0 });
    out.sort_by(|a, b| a.ms.total_cmp(&b.ms));
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::model::RunModel;

    #[test]
    fn a_demo_run_ends_with_every_mutant_decided() {
        let mut m = RunModel::new();
        for line in run(500) {
            m.apply(line);
        }
        let t = m.tally();
        assert_eq!(t.total(), 500);
        assert_eq!(t.pending + t.running, 0);
        assert_eq!(m.exit_code, Some(0));
        assert!(m.files.len() > 5);
    }
}
