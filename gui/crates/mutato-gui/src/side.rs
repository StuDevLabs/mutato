//! The sidebar: the score and outcome counts (or, with a file open, the selected mutant), what each warm lane
//! and cold slot is running, and the legend.

use gui_model::Status;
use gui_model::feed::Route;
use rune::{Color, El, Tx, col, el, row, text};

use crate::theme::{CAPS, MONO_BIG, MONO_NUM, MONO_SMALL, SMALL, duration, p, thousands};
use crate::{Gui, Screen};

pub fn side(s: &Gui) -> El {
    let t = p();
    let top = match (s.screen, s.selected) {
        (Screen::File(_), Some(m)) => detail(s, m),
        _ => score(s),
    };
    col()
        .key("side")
        .w(270.0)
        .h_full()
        .min_h(0.0)
        .fill(t.panel)
        .border(1.0, t.line)
        .scroll(rune::ScrollSpec { stick_bottom: false })
        .child(
            col()
                .key("side-pad")
                .w_full()
                .px(14.0)
                .py(12.0)
                .gap(16.0)
                .child(top)
                .child(lanes(s))
                .child(cold(s))
                .child(legend()),
        )
}

fn heading(label: &str, right: String) -> El {
    let t = p();
    row()
        .key(format!("h:{label}"))
        .w_full()
        .pb(6.0)
        .child(text(label.to_uppercase()).font(CAPS).color(t.faint))
        .child(el().grow(1.0))
        .child(text(right).font(CAPS).color(t.faint))
}

fn score(s: &Gui) -> El {
    let t = p();
    let tally = s.model.tally();
    let score = s.model.summary.and_then(|x| x.score).or_else(|| tally.score());
    let sub = if s.model.summary.is_some() {
        "final"
    } else if s.model.sweeping {
        "so far"
    } else if s.model.catalog_known() {
        "waiting for the sweep"
    } else {
        ""
    };
    let tile = |key: &'static str, n: usize, label: &'static str, c: Color| {
        col()
            .key(key)
            .grow(1.0)
            .px(8.0)
            .py(6.0)
            .radius(6.0)
            .fill(t.panel2)
            .border(1.0, t.line)
            .child(text(thousands(n as u64)).font(MONO_NUM).color(t.fg))
            .child(
                row()
                    .gap(5.0)
                    .center_y()
                    .child(el().size(8.0, 8.0).radius(2.0).fill(c))
                    .child(text(label).font(SMALL).color(t.dim)),
            )
    };
    col()
        .key("score")
        .w_full()
        .gap(8.0)
        .child(heading("Score", String::new()))
        .child(
            row()
                .key("score-row")
                .gap(8.0)
                .items_end()
                .child(text(score.map_or("—".into(), |x| format!("{x:.1}%"))).font(MONO_BIG).color(t.fg))
                .child(text(sub).font(SMALL).color(t.dim).pb(5.0)),
        )
        .child(
            row().key("tallies1").w_full().gap(6.0).child(tile("t-k", tally.killed, "killed", t.killed)).child(tile(
                "t-s",
                tally.survived,
                "survived",
                t.survived,
            )),
        )
        .child(
            row()
                .key("tallies2")
                .w_full()
                .gap(6.0)
                .child(tile("t-t", tally.timeout, "timeout", t.timeout))
                .child(tile("t-n", tally.no_coverage, "no coverage", t.nocov_edge)),
        )
}

fn detail(s: &Gui, i: usize) -> El {
    let t = p();
    let m = &s.model.mutants[i];
    let (label, fill) = match m.running {
        Some(gui_model::Runner::Lane(l)) => (format!("running · lane {}", l + 1), t.lane(l)),
        Some(gui_model::Runner::Cold) => ("running cold".to_string(), t.cold),
        None => (m.status.label().to_string(), t.status(m.status)),
    };
    let fact = |key: &'static str, k: &'static str, v: String| {
        row()
            .key(key)
            .w_full()
            .gap(8.0)
            .child(text(k).font(SMALL).color(t.dim))
            .child(el().grow(1.0))
            .child(text(v).font(MONO_SMALL).color(t.fg).truncate())
    };
    let change = match &m.replacement {
        Some(r) if r.is_empty() => "statement removed".to_string(),
        Some(r) => format!("→ {r}"),
        None => m.symbol.clone(),
    };
    let file = &s.model.files[m.file];
    let mut c = col()
        .key("detail")
        .w_full()
        .gap(8.0)
        .child(heading("Mutant", format!("#{}", m.id)))
        .child(row().key("pill-row").child(
            row().key("pill").px(9.0).py(2.0).radius(999.0).fill(fill).child(text(label).font(SMALL).color(t.on(fill))),
        ))
        .child(fact("f-op", "operator", m.op.clone()))
        .child(fact("f-change", "change", change))
        .child(fact(
            "f-where",
            "where",
            if file.unmapped {
                m.location.clone().unwrap_or_default()
            } else {
                format!("{}:{}", file.name, m.first_line())
            },
        ))
        .child(fact(
            "f-route",
            "route",
            match m.route {
                Route::Cold => "cold one-shot".into(),
                _ => "warm".into(),
            },
        ));
    if let Some(n) = m.covering {
        c = c.child(fact("f-cov", "covering tests", n.to_string()));
    }
    let why = match (m.running, m.status) {
        (Some(_), _) => format!(
            "Running its {} now.",
            m.covering.map_or("covering tests".into(), |n| format!("{n} covering tests"))
        ),
        (None, Status::Killed) => match m.killed_by.as_deref().filter(|t| readable_test(t)) {
            Some(test) => format!("Killed by {}", short_test(test)),
            None if m.settled => "Killed.".into(),
            None => "Killed. The test that failed arrives with the final verdicts.".into(),
        },
        (None, Status::Survived) => format!(
            "{} passed with this mutant active: nothing asserts on it.",
            m.covering.map_or("Every covering test".into(), |n| format!("All {n} covering tests"))
        ),
        (None, Status::Timeout) => if m.hard {
            "Overran its budget and the worker was hard-killed. Scored as a kill."
        } else {
            "Overran its budget; the await guard stopped it. Scored as a kill."
        }
        .into(),
        (None, Status::NoCoverage) => "No test reached this code in the coverage pass.".into(),
        (None, Status::CompileError) => "This mutant doesn't compile; it's left out of the score.".into(),
        _ => "Queued.".into(),
    };
    c = c.child(text(why).font(SMALL).color(t.dim).wrap());
    if let Some(d) = &m.detail {
        let first: String = d.lines().take(4).collect::<Vec<_>>().join("\n");
        c = c.child(
            col()
                .key("fail")
                .w_full()
                .px(8.0)
                .py(6.0)
                .radius(5.0)
                .fill(t.code_bg)
                .border(1.0, t.line)
                .child(text(first).font(MONO_SMALL).color(t.dim).wrap()),
        );
    }
    c
}

/// A test id as a reader wants it, `Class.Method(args)`: no namespace, none of TUnit's numeric id segments
/// (`Ns.MathsTests.1.1.InRange(System.Int32).4.1.0`), and argument types without theirs. A full id has no
/// spaces to wrap at until its arguments, so in the sidebar it ran out of the box.
fn short_test(id: &str) -> String {
    let (head, args) = match id.find('(') {
        Some(open) => {
            let close = id.rfind(')').filter(|&c| c > open).unwrap_or(id.len());
            (&id[..open], Some(&id[open + 1..close]))
        }
        None => (id, None),
    };
    let parts: Vec<&str> =
        head.split('.').filter(|s| !s.is_empty() && !s.bytes().all(|b| b.is_ascii_digit())).collect();
    if parts.is_empty() {
        return id.to_string();
    }
    let mut out = parts[parts.len().saturating_sub(2)..].join(".");
    if let Some(args) = args {
        // A plain dotted name (`System.Int32`), not a value (`1.5`, `"a.b"`) or a generic.
        let is_type = |a: &str| {
            a.contains('.')
                && a.chars().all(|c| c.is_alphanumeric() || c == '.' || c == '_')
                && a.split('.').all(|s| s.starts_with(|c: char| c.is_alphabetic()))
        };
        let args: Vec<&str> =
            args.split(", ").map(|a| if is_type(a) { a.rsplit('.').next().unwrap_or(a) } else { a }).collect();
        out = format!("{out}({})", args.join(", "));
    }
    out
}

/// Whether a `killed_by` reads as a test name. Under vstest it's an opaque hash, and the name is in the
/// verdict's reason instead.
fn readable_test(id: &str) -> bool {
    !(id.len() >= 16 && id.bytes().all(|b| b.is_ascii_hexdigit()))
}

fn lanes(s: &Gui) -> El {
    let t = p();
    let now = s.now_ms();
    let busy = s.model.lanes.iter().filter(|l| l.mutant.is_some()).count();
    let mut c = col()
        .key("lanes")
        .w_full()
        .gap(5.0)
        .child(heading("Warm workers", format!("{busy}/{} busy", s.model.lanes.len())));
    for (i, lane) in s.model.lanes.iter().enumerate() {
        let color = t.lane(i as u32);
        let respawning = lane.respawned_ms.is_some_and(|at| now - at < 900.0) && lane.mutant.is_none();
        let (what, clock, wc) = match lane.mutant {
            Some(m) => {
                let mu = &s.model.mutants[m];
                let f = &s.model.files[mu.file];
                (
                    format!("{}:{} {}", f.name.trim_end_matches(".cs"), mu.first_line(), mu.op),
                    duration(now - mu.since_ms),
                    t.fg,
                )
            }
            None if respawning => ("respawning…".into(), String::new(), t.timeout),
            None => ("idle".into(), String::new(), t.faint),
        };
        let mut r = row()
            .key(format!("lane{i}"))
            .w_full()
            .gap(6.0)
            .center_y()
            .child(el().size(8.0, 8.0).radius(2.0).fill(color))
            .child(text(format!("{}", i + 1)).font(MONO_SMALL).color(t.dim).w(16.0))
            .child(text(what).font(MONO_SMALL).color(wc).truncate())
            .child(el().grow(1.0))
            .child(text(clock).font(MONO_SMALL).color(t.dim));
        if let Some(m) = lane.mutant {
            r = r.on_press(move |s: &mut Gui, tx: &mut Tx| s.select(m, tx));
        }
        c = c.child(r);
    }
    c
}

fn cold(s: &Gui) -> El {
    let t = p();
    let now = s.now_ms();
    let mut c =
        col().key("cold").w_full().gap(5.0).child(heading("Cold one-shots", format!("{} queued", s.model.cold_queued)));
    if s.model.cold_running.is_empty() {
        c = c.child(text("idle").font(MONO_SMALL).color(t.faint));
    }
    for (k, &m) in s.model.cold_running.iter().enumerate() {
        let mu = &s.model.mutants[m];
        let f = &s.model.files[mu.file];
        c = c.child(
            row()
                .key(format!("cold{k}"))
                .w_full()
                .gap(6.0)
                .center_y()
                .on_press(move |s: &mut Gui, tx: &mut Tx| s.select(m, tx))
                .child(el().size(8.0, 8.0).radius(2.0).fill(if s.pulse { t.cold_stripe } else { t.cold }))
                .child(
                    text(format!(
                        "{}:{}{}",
                        f.name.trim_end_matches(".cs"),
                        mu.first_line(),
                        if mu.cold_suite { " · suite" } else { "" }
                    ))
                    .font(MONO_SMALL)
                    .color(t.fg)
                    .truncate(),
                )
                .child(el().grow(1.0))
                .child(text(duration(now - mu.since_ms)).font(MONO_SMALL).color(t.dim)),
        );
    }
    c
}

fn legend() -> El {
    let t = p();
    let item = |key: &'static str, c: Color, label: &'static str| {
        row()
            .key(key)
            .grow(1.0)
            .gap(5.0)
            .center_y()
            .child(el().size(8.0, 8.0).radius(2.0).fill(c))
            .child(text(label).font(SMALL).color(t.dim))
    };
    col()
        .key("legend")
        .w_full()
        .gap(4.0)
        .child(heading("Legend", String::new()))
        .child(row().key("lg1").w_full().child(item("lg-p", t.pending, "pending")).child(item(
            "lg-r",
            t.lanes[1],
            "running (lane)",
        )))
        .child(
            row()
                .key("lg2")
                .w_full()
                .child(item("lg-k", t.killed, "killed"))
                .child(item("lg-s", t.survived, "survived")),
        )
        .child(row().key("lg3").w_full().child(item("lg-t", t.timeout, "timeout")).child(item(
            "lg-n",
            t.nocov_edge,
            "no coverage",
        )))
        .child(row().key("lg4").w_full().child(item("lg-c", t.cold, "cold one-shot")).child(item(
            "lg-e",
            t.cerr,
            "compile error",
        )))
}

#[cfg(test)]
mod short_test_tests {
    use super::short_test;

    #[test]
    fn a_test_id_loses_its_namespace_and_tunit_numbering() {
        assert_eq!(
            short_test(
                "SampleLib.Tests.MathsTests.1.1.InRange_is_inclusive(System.Int32, System.Int32, System.Boolean).4.1.0"
            ),
            "MathsTests.InRange_is_inclusive(Int32, Int32, Boolean)"
        );
        assert_eq!(short_test("Lunr.Tests.TrimmerTests.Trims_both_ends"), "TrimmerTests.Trims_both_ends");
        assert_eq!(short_test("T.Kills"), "T.Kills");
        assert_eq!(short_test("Ns.C.M(x: 1.5, s: \"a.b\")"), "C.M(x: 1.5, s: \"a.b\")");
    }
}
