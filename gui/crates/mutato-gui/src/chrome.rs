//! The run's frame: title and clock, one chip per phase (the terminal's prepare card, as it fills in), the
//! progress bar split by outcome.

use gui_model::feed::PhaseState;
use rune::{Color, ColorScheme, El, Tx, col, el, row, text};

use crate::Gui;
use crate::theme::{MONO_SMALL, SMALL, UI, UI_BOLD, duration, p, thousands};

/// The title bar's height. The window draws its own bar (`App::titlebar`), so on macOS the traffic lights, and
/// on Windows the caption buttons, sit centred over this band.
pub const TITLEBAR_H: f32 = 40.0;

/// `insets` is what the window's own controls take of the title bar.
pub fn header(s: &Gui, insets: rune::ChromeInsets) -> El {
    let t = p();
    let m = &s.model;
    let title = if m.title.is_empty() { "waiting for mutato…".to_string() } else { m.title.clone() };
    let status = if let Some(code) = m.exit_code {
        format!("finished · exit {code}")
    } else if m.cut_off {
        "feed ended early".to_string()
    } else {
        String::new()
    };
    let mut top = row()
        .key("titlebar")
        .w_full()
        .h(TITLEBAR_H)
        .pl(insets.leading + 14.0)
        .pr(insets.trailing + 14.0)
        .gap(10.0)
        .center_y()
        .window_drag()
        .fill(t.chrome)
        .border(1.0, t.line)
        .child(text("mutato").font(UI_BOLD).color(t.brand))
        .child(text(title).font(UI).color(t.dim).truncate())
        .child(el().grow(1.0))
        .child(text(status).font(SMALL).color(if m.cut_off { t.timeout } else { t.dim }))
        .child(text(duration(s.now_ms())).font(MONO_SMALL).color(t.dim))
        .child(scheme_switch(s));
    if s.live && !m.finished() {
        let label = if s.aborts == 0 { "Abort run" } else { "Kill now" };
        top = top.child(
            row()
                .key("abort")
                .role("button")
                .label(label)
                .px(10.0)
                .py(3.0)
                .radius(6.0)
                .fill(t.panel2)
                .border(1.0, if s.aborts == 0 { t.line } else { t.survived })
                .on_press(|s: &mut Gui| s.abort())
                .child(text(label).font(SMALL).color(t.fg)),
        );
    }

    let mut chips = row().key("phases").w_full().px(14.0).pt(10.0).pb(4.0).gap(6.0).flex_wrap();
    for (i, phase) in m.phases.iter().enumerate() {
        let (glyph, gc, fg, fill, edge) = match phase.state {
            PhaseState::Done => ("✓", t.killed, t.fg, t.panel, t.line),
            PhaseState::Failed => ("✗", t.survived, t.fg, t.panel, t.survived.alpha(0.6)),
            _ => ("◐", t.accent, t.fg, t.panel2, t.accent.alpha(0.5)),
        };
        let detail = live_detail(s, &phase.name, phase.state).or_else(|| phase.detail.clone()).unwrap_or_default();
        chips = chips.child(
            row()
                .key(format!("phase{i}"))
                .px(9.0)
                .py(4.0)
                .gap(6.0)
                .center_y()
                .radius(999.0)
                .fill(fill)
                .border(1.0, edge)
                .child(text(glyph).font(SMALL).color(gc))
                .child(text(phase.name.clone()).font(SMALL).color(fg))
                .child(text(detail).font(MONO_SMALL).color(t.dim)),
        );
    }

    // One scan of the mutants for both the label and the bar.
    let tally = s.model.tally();
    let (left, right) = progress_label(s, &tally);
    col()
        .key("header")
        .w_full()
        .child(top)
        .child(chips)
        .child(
            row()
                .key("barlabel")
                .w_full()
                .px(14.0)
                .pt(4.0)
                .child(text(left).font(MONO_SMALL).color(t.dim))
                .child(el().grow(1.0))
                .child(text(right).font(MONO_SMALL).color(t.dim)),
        )
        .child(el().key("barpad").w_full().px(14.0).pt(4.0).pb(10.0).child(bar(&tally)))
}

/// The appearance switch: shows what's in force and steps to the next on a click.
fn scheme_switch(s: &Gui) -> El {
    let t = p();
    let (glyph, now) = match s.scheme {
        ColorScheme::System => ("◐", "Appearance: system"),
        ColorScheme::Light => ("☀", "Appearance: light"),
        ColorScheme::Dark => ("☾", "Appearance: dark"),
    };
    row()
        .key("scheme")
        .role("button")
        .label(now)
        .help(format!("{now} (click to change)"))
        .w(26.0)
        .h(22.0)
        .center()
        .radius(6.0)
        .fill(t.panel2)
        .border(1.0, t.line)
        .on_press(|s: &mut Gui, tx: &mut Tx| s.next_scheme(tx))
        .child(text(glyph).font(SMALL).color(t.dim))
}

/// The live part of a running phase's chip: build and coverage-pass counts.
fn live_detail(s: &Gui, name: &str, state: PhaseState) -> Option<String> {
    if state != PhaseState::Start {
        return None;
    }
    let m = &s.model;
    match name {
        "build" => m.build.as_ref().map(|(d, t, p)| {
            let count = if *t > 0 { format!("{d}/{t}") } else { d.to_string() };
            format!("{count}{}", p.as_ref().map(|p| format!(" · {p}")).unwrap_or_default())
        }),
        "coverage" => m.coverage.map(|(d, t)| {
            if t > 0 { format!("{}/{}", thousands(d), thousands(t)) } else { format!("{} tests", thousands(d)) }
        }),
        _ => None,
    }
}

fn progress_label(s: &Gui, tally: &gui_model::model::Tally) -> (String, String) {
    let m = &s.model;
    if !m.catalog_known() {
        return match &m.build {
            Some((d, t, _)) if *t > 0 => ("building…".into(), format!("{d}/{t} projects")),
            _ => ("starting…".into(), String::new()),
        };
    }
    let left = format!("{} / {} mutants scored", thousands(tally.decided() as u64), thousands(tally.total() as u64));
    let right = match m.eta {
        Some((left_ms, at)) if !m.finished() => {
            let left = (left_ms - (s.now_ms() - at)).max(0.0);
            format!("~{} left", duration(left))
        }
        _ => String::new(),
    };
    (left, right)
}

fn bar(tally: &gui_model::model::Tally) -> El {
    let t = p();
    let mut bar = row().key("bar").w_full().h(8.0).radius(4.0).fill(t.pending).clip_rounded(4.0);
    if tally.total() == 0 {
        return bar;
    }
    let parts: [(usize, Color, &str); 6] = [
        (tally.killed, t.killed, "k"),
        (tally.timeout, t.timeout, "t"),
        (tally.survived, t.survived, "s"),
        (tally.no_coverage, t.nocov_edge, "n"),
        (tally.compile_error, t.cerr, "e"),
        (tally.running, t.accent, "r"),
    ];
    for (n, c, k) in parts {
        if n > 0 {
            bar = bar.child(el().key(format!("bar-{k}")).h_full().grow(n as f32).fill(c));
        }
    }
    if tally.pending > 0 {
        bar = bar.child(el().key("bar-p").h_full().grow(tally.pending as f32));
    }
    bar
}
