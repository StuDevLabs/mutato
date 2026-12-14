//! The mutant map: one tile per source file, grouped by folder, with a small square per mutant in source order.
//! A square takes its lane's colour while a warm worker runs it and settles to its verdict's colour after.
//!
//! A run can have tens of thousands of mutants, and Rune commits about 5k elements in 10 ms, so a square is
//! never an element. Each tile's squares are one canvas of rect primitives (no triangulation), and each tile
//! sits in a `memo` keyed by its file's version, so a frame re-commits only the tiles whose mutants changed.

use std::collections::BTreeMap;

use gui_model::model::tile_cols;
use rune::shape::Shape;
use rune::{El, Tx, canvas_with, col, el, memo, row, text};

use crate::Gui;
use crate::theme::{CAPS, MONO_SMALL, SMALL, UI_BOLD, is_dark, p, thousands};

pub const CELL: f32 = 9.0;
pub const PITCH: f32 = 11.0;

pub fn map(s: &Gui) -> El {
    let t = p();
    let m = &s.model;
    let body = if !m.catalog_known() || m.files.is_empty() {
        col().key("placeholder").w_full().padding(40.0).center().radius(6.0).border(1.0, t.line).child(
            text(if m.catalog_known() {
                "The run found nothing to mutate."
            } else if m.finished() {
                "The run ended before it had a mutant catalog."
            } else {
                "The map fills in once the build has produced the mutant catalog."
            })
            .font(SMALL)
            .color(t.faint),
        )
    } else {
        let mut sections: BTreeMap<&str, Vec<usize>> = BTreeMap::new();
        for (i, f) in m.files.iter().enumerate() {
            sections.entry(if f.unmapped { "~" } else { f.dir.as_str() }).or_default().push(i);
        }
        let mut flow = row().key("sections").w_full().flex_wrap().gap(14.0).items_start();
        for (dir, files) in sections {
            let label = match dir {
                "" => "./".to_string(),
                "~" => "no source mapping".to_string(),
                d => d.to_string(),
            };
            let mut tiles = row().key(format!("tiles:{dir}")).w_full().flex_wrap().gap(6.0).items_start();
            for f in files {
                tiles = tiles.child(tile(s, f));
            }
            flow = flow.child(
                col()
                    .key(format!("sect:{dir}"))
                    // Shrinks to the line, so a folder with more tiles than fit wraps them instead of running off.
                    .shrink()
                    .min_w(0.0)
                    .gap(4.0)
                    .child(text(label).font(MONO_SMALL).color(t.faint))
                    .child(tiles),
            );
        }
        flow
    };
    let count = if m.catalog_known() {
        format!("{} mutants in {} files", thousands(m.mutants.len() as u64), thousands(m.files.len() as u64))
    } else {
        "—".into()
    };
    col()
        .key("map")
        .w_full()
        .h_full()
        .min_h(0.0)
        .child(
            row()
                .key("map-toolbar")
                .w_full()
                .px(14.0)
                .pt(10.0)
                .pb(8.0)
                .gap(8.0)
                .child(text("Mutant map").font(UI_BOLD).color(t.fg))
                .child(text(count).font(SMALL).color(t.dim))
                .child(el().grow(1.0))
                .child(text("click a file or a square to open it").font(CAPS).color(t.faint)),
        )
        .child(
            col()
                .key("map-scroll")
                .w_full()
                .grow(1.0)
                .min_h(0.0)
                .scroll(rune::ScrollSpec { stick_bottom: false })
                .child(el().key("map-pad").w_full().px(14.0).pb(14.0).child(body)),
        )
}

fn tile(s: &Gui, f: usize) -> El {
    let m = &s.model;
    let file = &m.files[f];
    let tally = m.file_tally(f);
    let running = tally.running > 0;
    let version = (is_dark(), file.version, running && s.pulse, s.selected.filter(|&i| m.mutants[i].file == f));
    memo(format!("tile:{f}"), version, || {
        let t = p();
        let n = file.mutants.len();
        let cols = tile_cols(n).min(n.max(1));
        let rows = n.div_ceil(cols.max(1));
        let w = cols as f32 * PITCH - (PITCH - CELL);
        let h = rows as f32 * PITCH - (PITCH - CELL);
        let cells: Vec<(rune::Color, bool)> = file
            .mutants
            .iter()
            .map(|&i| {
                let mu = &m.mutants[i];
                (t.cell(mu, s.pulse), mu.status == gui_model::Status::NoCoverage && mu.running.is_none())
            })
            .collect();
        let edge = t.nocov_edge;
        let ids: Vec<usize> = file.mutants.clone();
        let grid = canvas_with(move |_, _| {
            let mut sh = Shape::new();
            for (k, (c, hollow)) in cells.iter().enumerate() {
                let x = (k % cols) as f32 * PITCH;
                let y = (k / cols) as f32 * PITCH;
                if *hollow {
                    sh = sh.rounded_rect([x, y, CELL, CELL], 1.5, edge).rounded_rect(
                        [x + 1.0, y + 1.0, CELL - 2.0, CELL - 2.0],
                        1.0,
                        *c,
                    );
                } else {
                    sh = sh.rounded_rect([x, y, CELL, CELL], 1.5, *c);
                }
            }
            sh
        })
        .key(format!("cells{f}"))
        .size(w, h)
        .on_press(move |s: &mut Gui, tx: &mut Tx| {
            let hit = tx.press_point().and_then(|pt| {
                let (cx, cy) = ((pt.x / PITCH) as usize, (pt.y / PITCH) as usize);
                (cx < cols).then(|| ids.get(cy * cols + cx).copied()).flatten()
            });
            match hit {
                Some(i) => s.select(i, tx),
                None => s.open_file(f, tx),
            }
        });
        let done = tally.decided();
        let badge = if n > 0 && done == n {
            if tally.survived > 0 {
                text(format!("{} ✗", tally.survived)).font(MONO_SMALL).color(t.survived)
            } else if tally.no_coverage > 0 {
                // Nothing survived, but nothing tested these either: not a pass.
                text(format!("{} ○", tally.no_coverage)).font(MONO_SMALL).color(t.dim)
            } else if tally.killed + tally.timeout == 0 {
                // Every mutant failed to compile, so no test ever ran against one: not a pass either.
                text(format!("{} !", tally.compile_error))
                    .font(MONO_SMALL)
                    .color(t.status(gui_model::Status::CompileError))
            } else {
                text("✓").font(MONO_SMALL).color(t.killed)
            }
        } else {
            text(format!("{done}/{n}")).font(MONO_SMALL).color(t.dim)
        };
        let name = file.name.trim_end_matches(".cs").trim_end_matches(".fs").to_string();
        col()
            .key(format!("tile:{f}"))
            .role("button")
            .label(file.path.clone())
            .help(file.path.clone())
            .w((w + 12.0).max(132.0))
            .padding(6.0)
            .pt(5.0)
            .gap(4.0)
            .radius(6.0)
            .fill(t.panel)
            .border(1.0, t.line)
            .on_press(move |s: &mut Gui, tx: &mut Tx| s.open_file(f, tx))
            .child(
                row()
                    .key(format!("tname{f}"))
                    .w_full()
                    .gap(6.0)
                    .child(text(name).font(MONO_SMALL).color(t.fg).truncate())
                    .child(el().grow(1.0))
                    .child(badge),
            )
            .child(grid)
    })
}
