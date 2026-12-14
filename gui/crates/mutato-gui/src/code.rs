//! A file's source with its mutants in place: a square per mutant in the gutter, each mutated span underlined
//! in its status colour (its lane's while it runs) and clickable, and the selected snippet's mutations opened under
//! its line.
//!
//! Lines are `virtual_rows`, so a 5,000-line file mounts only what's on screen; colour comes from rune-kit's
//! built-in lexers (`csharp`, `fsharp`).

use std::borrow::Cow;
use std::cell::RefCell;
use std::rc::Rc;

use gui_model::model::File;
use rune::shape::Shape;
use rune::text::Span;
use rune::{Color, El, Tx, canvas_with, col, el, row, text};
use rune_kit::syntax::{self, Highlight, Paint, Syntax};

use crate::theme::{MONO, MONO_SMALL, SMALL, UI_BOLD, p};
use crate::{Gui, Screen};

pub const SCROLL_KEY: &str = "code-scroll";
pub const LINE_H: f32 = 18.0;
const MARK: f32 = 9.0;
const MARK_PITCH: f32 = 11.0;

pub fn file(s: &Gui, f: usize) -> El {
    let t = p();
    let file = &s.model.files[f];
    let tally = s.model.file_tally(f);
    let crumbs = row()
        .key("crumbs")
        .w_full()
        .px(14.0)
        .pt(10.0)
        .pb(8.0)
        .gap(10.0)
        .center_y()
        .child(
            row()
                .key("back")
                .role("button")
                .label("Back to the map")
                .px(9.0)
                .py(3.0)
                .radius(6.0)
                .fill(t.panel2)
                .border(1.0, t.line)
                .on_press(|s: &mut Gui| s.screen = Screen::Map)
                .child(text("← map").font(SMALL).color(t.fg)),
        )
        .child(text(file.dir.clone()).font(MONO_SMALL).color(t.faint))
        .child(text(file.name.clone()).font(MONO_SMALL).color(t.fg).truncate())
        .child(el().grow(1.0))
        .child(
            text(format!(
                "{} killed · {} survived · {} timeout · {} no coverage",
                tally.killed, tally.survived, tally.timeout, tally.no_coverage
            ))
            .font(MONO_SMALL)
            .color(t.dim),
        );

    let body = if file.unmapped { unmapped(s, f) } else { source(s, f) };
    col()
        .key("file")
        .w_full()
        .h_full()
        .min_h(0.0)
        .child(crumbs)
        .child(el().key("code-frame").w_full().grow(1.0).min_h(0.0).px(14.0).pb(14.0).child(body))
}

/// Which source line virtual row `i` shows, or None for the diff row under the selected mutant's line.
fn row_line(diff_after: Option<u32>, i: usize) -> Option<u32> {
    let n = i as u32 + 1;
    match diff_after {
        Some(at) if n == at + 1 => None,
        Some(at) if n > at + 1 => Some(n - 1),
        _ => Some(n),
    }
}

fn diff_after(s: &Gui, f: usize) -> Option<u32> {
    s.selected.filter(|&m| s.model.mutants[m].file == f).and_then(|m| s.model.mutants[m].span.map(|sp| sp[0]))
}

fn source(s: &Gui, f: usize) -> El {
    let t = p();
    let lines = s.model.files[f].line_count();
    let count = lines + usize::from(diff_after(s, f).is_some());
    col()
        .key(SCROLL_KEY)
        .w_full()
        .h_full()
        .min_h(0.0)
        .radius(6.0)
        .fill(t.code_bg)
        .border(1.0, t.line)
        .scroll(rune::ScrollSpec { stick_bottom: false })
        .child(col().key("lines").w_full().py(6.0).growth(rune::GrowthSpec::default()).virtual_rows(
            count,
            LINE_H,
            |s: &Gui, i| {
                let Screen::File(f) = s.screen else { return Cow::Borrowed("x") };
                match row_line(diff_after(s, f), i) {
                    Some(n) => Cow::Owned(format!("l{n}")),
                    None => Cow::Borrowed("diff"),
                }
            },
            |s: &Gui, i| {
                let Screen::File(f) = s.screen else { return el() };
                match row_line(diff_after(s, f), i) {
                    Some(n) => line_row(s, f, n),
                    None => diff_row(s),
                }
            },
        ))
}

fn line_row(s: &Gui, f: usize, n: u32) -> El {
    let t = p();
    let file = &s.model.files[f];
    let line = file.line(n);
    let here: Vec<usize> = file.by_line.get(&n).cloned().unwrap_or_default();
    let marks: Vec<rune::Color> = here.iter().map(|&i| t.cell(&s.model.mutants[i], s.pulse)).collect();
    let sel = s.selected.and_then(|m| here.iter().position(|&i| i == m));
    let ring = t.fg;
    let marks_w = (here.len() as f32 * MARK_PITCH).max(MARK_PITCH);
    let gutter = canvas_with(move |_, _| {
        let mut sh = Shape::new();
        for (k, c) in marks.iter().enumerate() {
            let x = 1.0 + k as f32 * MARK_PITCH;
            let y = (LINE_H - MARK) / 2.0;
            if sel == Some(k) {
                sh = sh.rounded_rect([x - 1.5, y - 1.5, MARK + 3.0, MARK + 3.0], 3.0, ring);
            }
            sh = sh.rounded_rect([x, y, MARK, MARK], 1.5, *c);
        }
        sh
    })
    .key(format!("marks{n}"))
    .size(marks_w + 2.0, LINE_H)
    .on_press(move |s: &mut Gui, tx: &mut Tx| {
        if let Some(pt) = tx.press_point()
            && let Some(&i) = here.get(((pt.x - 1.0).max(0.0) / MARK_PITCH) as usize)
        {
            s.select(i, tx);
        }
    });
    let segments = segments(s, file, n, line);
    let mut src = text(line.to_string())
        .key(format!("src{n}"))
        .font(MONO)
        .color(t.code_fg)
        .spans(line_spans(s, file, n, line))
        .single_line()
        .truncate();
    for (k, seg) in segments.iter().enumerate() {
        let count = seg.mutants.len();
        src = src.link(
            rune::Link::new(seg.start..seg.end, format!("s{n}:{k}"))
                .role("button")
                .label(format!("{}, {count} mutant{}", &line[seg.start..seg.end], if count == 1 { "" } else { "s" }))
                .hover(rune::LinkPaint::new().bg(t.tint.alpha(0.12))),
        );
    }
    let src = src.on_link(move |s: &mut Gui, id, tx| {
        if let Some(seg) = id.rsplit(':').next().and_then(|k| k.parse::<usize>().ok()).and_then(|k| segments.get(k)) {
            s.step_snippet(&seg.mutants, n, tx);
        }
    });
    row()
        .key(format!("l{n}"))
        .w_full()
        .h(LINE_H)
        .center_y()
        .child(
            row()
                .key(format!("no{n}"))
                .w(44.0)
                .pr(8.0)
                .justify_end()
                .child(text(n.to_string()).font(MONO).color(t.faint)),
        )
        .child(el().key(format!("mk{n}")).w(gutter_w(file)).child(gutter))
        .child(src)
}

/// The gutter's width, the same on every line of the file so the source columns line up: room for the busiest
/// line's markers, and never less than the 56pt that five take.
fn gutter_w(file: &File) -> f32 {
    (file.widest_line as f32 * MARK_PITCH + 1.0).max(56.0)
}

/// How far inside other spans on line `n` a span sits, smallest first: the fewest lines, then the shortest on
/// this line, then, between spans with the same lines that both cover this one whole, the one that starts later
/// and ends sooner.
fn inner_key(sp: [u32; 4], a: usize, b: usize) -> (u32, usize, std::cmp::Reverse<u32>, u32) {
    (sp[2] - sp[0], b - a, std::cmp::Reverse(sp[1]), sp[3])
}

/// A stretch of one line that the same mutants cover, innermost span first.
struct Segment {
    start: usize,
    end: usize,
    mutants: Vec<usize>,
}

/// Line `n` cut where the mutants covering it change, so that nested spans (`a` inside `a && b`) are separate
/// things to click. Unmutated stretches are left out.
fn segments(s: &Gui, file: &File, n: u32, line: &str) -> Vec<Segment> {
    let mut here: Vec<(usize, usize, usize)> = Vec::new();
    for &i in &file.mutants {
        if let Some((a, b)) = s.model.mutants[i].span.and_then(|sp| file.span_on_line(sp, n)) {
            here.push((a, b.min(line.len()), i));
        }
    }
    here.sort_by_key(|&(a, b, i)| {
        let sp = s.model.mutants[i].span.unwrap_or_default();
        (inner_key(sp, a, b), sp, i)
    });
    let mut cuts: Vec<usize> = here.iter().flat_map(|&(a, b, _)| [a, b]).collect();
    cuts.sort_unstable();
    cuts.dedup();
    cuts.windows(2)
        .filter_map(|w| {
            let mutants: Vec<usize> =
                here.iter().filter(|&&(a, b, _)| a <= w[0] && w[1] <= b).map(|&(_, _, i)| i).collect();
            (!mutants.is_empty()).then_some(Segment { start: w[0], end: w[1], mutants })
        })
        .collect()
}

/// The syntax colours of line `n`, with each mutated span underlined and the selected one's background lit.
fn line_spans(s: &Gui, file: &File, n: u32, line: &str) -> Vec<Span> {
    let t = p();
    let len = line.len();
    if len == 0 {
        return Vec::new();
    }
    let start = file.line_starts[n as usize - 1];
    let mut color: Vec<Option<Color>> = vec![None; len];
    let mut under: Vec<Option<Color>> = vec![None; len];
    let mut bg: Vec<Option<Color>> = vec![None; len];

    let lang = match file.lang.as_str() {
        "fsharp" => "fsharp",
        _ => "csharp",
    };
    let highlights = highlights(lang, &file.text);
    let from = highlights.partition_point(|(r, _)| r.end <= start);
    for (r, paint) in highlights[from..].iter() {
        if r.start >= start + len {
            break;
        }
        let c = paint_color(*paint);
        for b in r.start.max(start)..r.end.min(start + len) {
            color[b - start] = Some(c);
        }
    }

    let mut selected = None;
    // Outermost first, so a nested span's colour shows over the one around it; on one span, a survivor shows.
    let mut here: Vec<(usize, [u32; 4], usize, usize)> = file
        .mutants
        .iter()
        .filter_map(|&i| {
            let span = s.model.mutants[i].span?;
            file.span_on_line(span, n).map(|(a, b)| (i, span, a, b))
        })
        .collect();
    here.sort_by_key(|&(i, sp, a, b)| {
        (std::cmp::Reverse(inner_key(sp, a, b)), s.model.mutants[i].status == gui_model::Status::Survived)
    });
    for (i, _, a, b) in here {
        let m = &s.model.mutants[i];
        if s.selected == Some(i) {
            selected = Some((a, b));
            continue;
        }
        let c = match m.running {
            Some(_) => t.cell(m, false),
            None => t.status(m.status),
        };
        for u in under.iter_mut().take(b.min(len)).skip(a) {
            *u = Some(c);
        }
    }
    if let Some((a, b)) = selected {
        let m = &s.model.mutants[s.selected.unwrap()];
        let c = if m.running.is_some() { t.cell(m, false) } else { t.status(m.status) };
        for k in a..b.min(len) {
            under[k] = Some(c);
            bg[k] = Some(t.tint.alpha(0.08));
        }
    }

    let mut spans = Vec::new();
    let mut k = 0;
    while k < len {
        let key = (color[k], under[k], bg[k]);
        let mut e = k + 1;
        while e < len && (color[e], under[e], bg[e]) == key {
            e += 1;
        }
        if key != (None, None, None) && line.is_char_boundary(k) && line.is_char_boundary(e) {
            let mut sp = Span::new(k, e);
            sp.color = key.0;
            sp.underline = key.1;
            sp.bg = key.2;
            spans.push(sp);
        }
        k = e;
    }
    spans
}

/// A file's text by its address and length, and its language.
type HighlightKey = (usize, usize, &'static str);

thread_local! {
    /// The last file's highlights, by its text's address and length. rune-kit caches them too, but finds them by
    /// hashing the whole text, which every visible line's row would otherwise do again.
    static HIGHLIGHTS: RefCell<Option<(HighlightKey, Rc<[Highlight]>)>> = const { RefCell::new(None) };
}

fn highlights(lang: &'static str, text: &str) -> Rc<[Highlight]> {
    let key = (text.as_ptr() as usize, text.len(), lang);
    HIGHLIGHTS.with_borrow_mut(|cache| match cache {
        Some((k, h)) if *k == key => h.clone(),
        _ => {
            let h = syntax::Highlighter::builtin().highlight(Some(lang), text);
            *cache = Some((key, h.clone()));
            h
        }
    })
}

fn paint_color(paint: Paint) -> Color {
    let t = p();
    match paint {
        Paint::Color(c) => c,
        Paint::Kind(k) => match k {
            Syntax::Keyword => t.keyword,
            Syntax::String | Syntax::Regex => t.string,
            Syntax::Number => t.number,
            Syntax::Comment => t.comment,
            Syntax::Type | Syntax::Attribute => t.ty,
            Syntax::Function => t.function,
            Syntax::Inserted => t.added,
            Syntax::Deleted => t.removed,
            _ => t.code_fg,
        },
    }
}

/// The selected snippet's mutations, under its line: the original with the changed part struck, then each mutant
/// that replaces that same span. Clicking one selects it.
fn diff_row(s: &Gui) -> El {
    let t = p();
    let Some(selected) = s.selected else { return el().key("diff") };
    let m = &s.model.mutants[selected];
    let file = &s.model.files[m.file];
    let Some(span) = m.span else { return el().key("diff") };
    let line = file.line(span[0]);
    let (a, b) = file.span_on_line(span, span[0]).unwrap_or((line.len(), line.len()));
    let indent = line.len() - line.trim_start().len();
    let a = a.max(indent);
    let before = &line[indent..a];
    let removed = &line[a..b.max(a)];
    let after = if span[2] > span[0] { "" } else { &line[b.max(a)..] };
    let pre = 2 + before.len();
    let mut del = Span::new(pre, pre + removed.len());
    del.bg = Some(t.removed_bg.alpha(0.6));
    let mut list =
        col().key("diff-box").w_full().px(8.0).py(6.0).gap(2.0).radius(5.0).fill(t.panel).border(1.0, t.line).child(
            text(format!("- {before}{removed}{after}"))
                .key("diff-minus")
                .font(MONO)
                .color(t.removed)
                .spans(vec![del])
                .single_line()
                .truncate()
                .pl(MARK + 8.0),
        );
    for &i in file.mutants.iter().filter(|&&i| s.model.mutants[i].span == Some(span)) {
        let m = &s.model.mutants[i];
        let repl =
            m.replacement.clone().unwrap_or_else(|| m.symbol.split("->").nth(1).unwrap_or("?").trim().to_string());
        let shown = if repl.is_empty() { "/* removed */" } else { repl.as_str() };
        let rest = after;
        let mut ins = Span::new(pre, pre + shown.len());
        ins.bg = Some(t.added_bg.alpha(0.6));
        list = list.child(
            row()
                .key(format!("diff-m{i}"))
                .role("button")
                .label(format!("Mutant {}: {} {shown}", m.id, m.op))
                .w_full()
                .px(2.0)
                .gap(6.0)
                .center_y()
                .radius(3.0)
                .fill(if i == selected { t.tint.alpha(0.07) } else { Color::TRANSPARENT })
                .on_press(move |s: &mut Gui| s.selected = Some(i))
                .child(el().size(MARK, MARK).radius(1.5).fill(t.cell(m, s.pulse)))
                .child(
                    text(format!("+ {before}{shown}{rest}"))
                        .font(MONO)
                        .color(t.added)
                        .spans(vec![ins])
                        .single_line()
                        .truncate(),
                )
                .child(el().grow(1.0))
                .child(text(format!("{} · {}", m.op, m.status.label())).font(MONO_SMALL).color(t.dim)),
        );
    }
    col().key("diff").w_full().pl(100.0).pr(12.0).py(4.0).child(list)
}

/// Mutants with no source mapping: a list of where they are, since there are no lines to put them on.
fn unmapped(s: &Gui, f: usize) -> El {
    let t = p();
    let file = &s.model.files[f];
    let mut list = col().key("unmapped-list").w_full().gap(2.0).py(6.0);
    for &i in &file.mutants {
        let m = &s.model.mutants[i];
        let c = t.cell(m, s.pulse);
        list = list.child(
            row()
                .key(format!("um{i}"))
                .w_full()
                .px(10.0)
                .py(3.0)
                .gap(10.0)
                .center_y()
                .radius(4.0)
                .fill(if s.selected == Some(i) { t.panel2 } else { Color::TRANSPARENT })
                .on_press(move |s: &mut Gui| s.selected = Some(i))
                .child(el().size(MARK, MARK).radius(1.5).fill(c))
                .child(text(format!("#{}", m.id)).font(MONO).color(t.dim))
                .child(text(m.location.clone().unwrap_or_default()).font(MONO).color(t.fg).truncate())
                .child(el().grow(1.0))
                .child(text(format!("{} · {}", m.op, m.symbol)).font(MONO_SMALL).color(t.dim)),
        );
    }
    col()
        .key(SCROLL_KEY)
        .w_full()
        .h_full()
        .min_h(0.0)
        .radius(6.0)
        .fill(t.code_bg)
        .border(1.0, t.line)
        .scroll(rune::ScrollSpec { stick_bottom: false })
        .child(text("These mutants have no source position (IL-level).").font(UI_BOLD).color(t.dim))
        .child(list)
}
