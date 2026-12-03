//! The run's notes, in three depths. The status bar names the topics each stage had something to say about;
//! resting on a stage shows a card with a line per note; clicking it opens the run log drawer with all of it.

use std::time::Duration;

use gui_model::notes::{Note, Stage};
use rune::{Align, Color, El, Side, col, el, row, text};

use crate::Gui;
use crate::theme::{CAPS, MONO_SMALL, SMALL, UI_BOLD, duration, p};

const BAR_H: f32 = 30.0;
const DRAWER_H: f32 = 230.0;
/// The most notes a card lists, and the most continuation lines the drawer gives one note.
const CARD_NOTES: usize = 9;
const MORE_LINES: usize = 40;

/// Which of the run's notes to show.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Filter {
    All,
    Warnings,
    Stage(Stage),
}

impl Filter {
    fn takes(self, n: &Note) -> bool {
        match self {
            Filter::All => true,
            Filter::Warnings => n.warn,
            Filter::Stage(st) => n.stage == st,
        }
    }

    fn label(self) -> &'static str {
        match self {
            Filter::All => "Run log",
            Filter::Warnings => "Warnings",
            Filter::Stage(st) => st.label(),
        }
    }

    pub fn key(self) -> String {
        format!("log-{}", self.label().to_lowercase().replace(' ', "-"))
    }
}

fn notes(s: &Gui, f: Filter) -> Vec<&Note> {
    s.model.notes.iter().filter(|n| f.takes(n)).collect()
}

/// A press on a group: its notes in the drawer, or the drawer closed when it already shows them.
fn toggle(s: &mut Gui, f: Filter) {
    s.log = if s.log == Some(f) { None } else { Some(f) };
    s.peek = None;
}

/// The status bar: the warnings, then each stage with the topics it had notes on.
pub fn bar(s: &Gui) -> El {
    let t = p();
    let mut bar =
        row().key("statusbar").w_full().h(BAR_H).px(8.0).gap(2.0).center_y().fill(t.chrome).border(1.0, t.line);
    if s.model.notes.is_empty() {
        return bar.child(text("notes from the run appear here").font(CAPS).color(t.faint).px(6.0));
    }
    let warnings = notes(s, Filter::Warnings).len();
    if warnings > 0 {
        let label = format!("{warnings} warning{}", if warnings == 1 { "" } else { "s" });
        bar = bar.child(
            group(s, Filter::Warnings)
                .child(text("!").font(UI_BOLD).color(t.timeout))
                .child(text(label).font(SMALL).color(t.timeout)),
        );
    }
    for stage in Stage::ALL {
        let mine = notes(s, Filter::Stage(stage));
        if mine.is_empty() {
            continue;
        }
        let mut topics: Vec<&str> = Vec::new();
        for n in &mine {
            if !topics.contains(&n.topic.as_str()) {
                topics.push(&n.topic);
            }
        }
        bar = bar.child(
            group(s, Filter::Stage(stage))
                .shrink()
                .min_w(0.0)
                .child(text(stage.label()).font(SMALL).color(t.fg))
                .child(text(topics.join(" · ")).font(MONO_SMALL).color(t.dim).truncate()),
        );
    }
    let open = s.log == Some(Filter::All);
    bar.child(el().grow(1.0)).child(
        group(s, Filter::All)
            .child(text("Run log").font(SMALL).color(t.fg))
            .child(text(s.model.notes.len().to_string()).font(MONO_SMALL).color(t.dim))
            .child(text(if open { "▾" } else { "▴" }).font(SMALL).color(t.dim)),
    )
}

fn group(s: &Gui, f: Filter) -> El {
    let t = p();
    let on = s.log == Some(f);
    let g = row()
        .key(f.key())
        .role("button")
        .label(format!("{}: show the notes", f.label()))
        .px(8.0)
        .py(3.0)
        .gap(7.0)
        .center_y()
        .radius(6.0)
        .fill(if on { t.panel2 } else { Color::TRANSPARENT })
        .border(1.0, if on { t.line } else { Color::TRANSPARENT })
        .hover_fill(t.panel2)
        .on_press(move |s: &mut Gui| toggle(s, f));
    if f == Filter::All {
        return g; // Its card would be the whole log.
    }
    g.hover_delays(Duration::from_millis(120), Duration::from_millis(60)).on_hover_change(
        move |s: &mut Gui, inside, _| {
            if inside {
                s.peek = Some(f);
            } else if s.peek == Some(f) {
                s.peek = None;
            }
        },
    )
}

/// The card over the group under the pointer: a line per note. The open drawer says more, so it has none.
pub fn card(s: &Gui) -> Option<El> {
    let f = s.peek.filter(|_| s.log.is_none())?;
    let t = p();
    let mine = notes(s, f);
    if mine.is_empty() {
        return None;
    }
    let mut list = col().key("peek-notes").w_full().gap(6.0);
    let mut last = "";
    for (i, n) in mine.iter().take(CARD_NOTES).enumerate() {
        list = list.child(
            row()
                .key(format!("peek{i}"))
                .w_full()
                .gap(10.0)
                .items_start()
                .child(topic(if n.topic == last { "" } else { &n.topic }, n.warn))
                .child(text(n.head.clone()).font(SMALL).color(t.fg).wrap().grow(1.0).min_w(0.0)),
        );
        last = &n.topic;
    }
    let hidden = mine.len().saturating_sub(CARD_NOTES);
    let hint =
        if hidden > 0 { format!("{hidden} more · click for all of it") } else { "click for the detail".to_string() };
    Some(
        col()
            .key("peek")
            .w(440.0)
            .padding(12.0)
            .gap(9.0)
            .radius(8.0)
            .fill(t.panel2)
            .border(1.0, t.line)
            .shadow(6.0, 24.0, Color::BLACK.alpha(0.5))
            .child(text(f.label().to_uppercase()).font(CAPS).color(t.faint))
            .child(list)
            .child(text(hint).font(CAPS).color(t.faint))
            .anchored(f.key(), Side::Top, Align::Start, 8.0),
    )
}

fn topic(name: &str, warn: bool) -> El {
    let t = p();
    el().w(86.0).child(text(name.to_string()).font(MONO_SMALL).color(if warn { t.timeout } else { t.dim }).truncate())
}

/// The run log, over the status bar: each note with when it came, what it says and why.
pub fn drawer(s: &Gui) -> Option<El> {
    let f = s.log?;
    let t = p();
    let mut list = col().key("log-rows").w_full().px(14.0).py(8.0).gap(9.0);
    for (i, n) in notes(s, f).into_iter().enumerate() {
        let mut body = col()
            .key(format!("log-body{i}"))
            .grow(1.0)
            .min_w(0.0)
            .gap(2.0)
            .child(text(n.head.clone()).font(SMALL).color(t.fg).wrap());
        if !n.rest.is_empty() {
            body = body.child(text(n.rest.clone()).font(SMALL).color(t.dim).wrap());
        }
        if !n.more.is_empty() {
            let mut lines = n.more.iter().take(MORE_LINES).cloned().collect::<Vec<_>>().join("\n");
            if n.more.len() > MORE_LINES {
                lines.push_str(&format!("\n… {} more lines, in the terminal", n.more.len() - MORE_LINES));
            }
            body = body.child(text(lines).font(SMALL).color(t.dim).wrap());
        }
        list = list.child(
            row()
                .key(format!("log-row{i}"))
                .w_full()
                .gap(10.0)
                .items_start()
                .child(el().w(44.0).child(text(duration(n.ms)).font(MONO_SMALL).color(t.faint)))
                .child(topic(&n.topic, n.warn))
                .child(body),
        );
    }
    Some(
        col()
            .key("log")
            .w_full()
            .h(DRAWER_H)
            .fill(t.panel)
            .border(1.0, t.line)
            .child(
                row()
                    .key("log-head")
                    .w_full()
                    .px(14.0)
                    .py(7.0)
                    .gap(8.0)
                    .center_y()
                    .child(text(f.label()).font(UI_BOLD).color(t.fg))
                    .child(el().grow(1.0))
                    .child(
                        row()
                            .key("log-close")
                            .role("button")
                            .label("Close the run log")
                            .px(8.0)
                            .py(2.0)
                            .radius(6.0)
                            .hover_fill(t.panel2)
                            .on_press(|s: &mut Gui| s.log = None)
                            .child(text("close  esc").font(CAPS).color(t.dim)),
                    ),
            )
            .child(
                // Keyed by what it lists, so another group's notes start at their own top.
                col()
                    .key(format!("{}-scroll", f.key()))
                    .w_full()
                    .grow(1.0)
                    .min_h(0.0)
                    .scroll(rune::ScrollSpec { stick_bottom: false })
                    .child(list),
            ),
    )
}
