//! `mutato-gui`: a live window on a mutato run (`docs/run-gui/PLAN.md`).
//!
//! ```sh
//! mutato --gui                                 # mutato starts this and writes the feed to its stdin
//! mutato-gui --replay run.feed.jsonl [--speed 4]   # a recorded feed; --speed 0 loads it at once
//! mutato-gui --demo 20000 [--speed 8]          # a synthetic run: the map's stress test
//! mutato-gui --demo 600 --until 30 --snap out.png # headless, 30 s into the run (debug builds)
//! ```
//!
//! It only ever watches. Closing the window leaves the run alone; the abort button writes `abort` on stdout,
//! which mutato reads as a Ctrl-C.

// No console window on Windows: mutato starts this with its stdin and stdout piped, which a GUI-subsystem
// process still reads and writes.
#![cfg_attr(all(windows, not(debug_assertions)), windows_subsystem = "windows")]

mod chrome;
mod code;
mod log;
mod map;
mod side;
#[cfg(test)]
mod tests;
mod theme;

use std::io::Write;
use std::sync::Arc;
use std::time::Duration;

use gui_model::RunModel;
use gui_model::source::{self, Inbox};
use rune::{App, AppSpec, Cx, El, Key, KeyEvent, Tx, Waker, col, row};

/// Which page fills the main pane.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Screen {
    Map,
    File(usize),
}

pub struct Gui {
    pub model: RunModel,
    inbox: Option<Arc<Inbox>>,
    pub screen: Screen,
    /// The selected mutant (an index into the model's mutants).
    pub selected: Option<usize>,
    /// How feed time maps to the frame clock: lines arrive at `speed` × real time (0 when loaded at once).
    speed: f64,
    /// The frame clock (seconds) when the last line arrived, so clocks keep running between lines.
    last_line_t: f64,
    pub frame_t: f64,
    /// Alternates a few times a second while anything runs: running cells breathe.
    pub pulse: bool,
    /// How many times abort was asked for: the second press kills.
    pub aborts: u8,
    /// Whether mutato is on the other end of stdout to hear an abort.
    pub live: bool,
    /// The status bar group under the pointer, whose summary card shows.
    pub peek: Option<log::Filter>,
    /// What the run log drawer lists, while it's open.
    pub log: Option<log::Filter>,
    /// The run clock as last drawn, so the window redraws when it changes and not otherwise.
    clock: String,
    /// A `--show` that named no file yet: a paced replay's catalog comes after the window opens.
    show: Option<String>,
    /// Light, dark, or whatever the system is (the default); the titlebar's switch steps through them.
    pub scheme: rune::ColorScheme,
}

impl Gui {
    /// Feed time now: the last line's time plus however long ago it arrived, until the run is over.
    pub fn now_ms(&self) -> f64 {
        if self.model.finished() || self.speed == 0.0 {
            self.model.now_ms
        } else {
            self.model.now_ms + (self.frame_t - self.last_line_t).max(0.0) * 1000.0 * self.speed
        }
    }

    pub fn open_file(&mut self, file: usize, tx: &mut Tx) {
        self.screen = Screen::File(file);
        let keep = self.selected.is_some_and(|m| self.model.mutants[m].file == file);
        if !keep {
            self.selected = self.model.files[file]
                .mutants
                .iter()
                .copied()
                .find(|&m| self.model.mutants[m].status == gui_model::Status::Survived);
        }
        self.reveal_selected(tx);
    }

    pub fn select(&mut self, mutant: usize, tx: &mut Tx) {
        self.selected = Some(mutant);
        self.screen = Screen::File(self.model.mutants[mutant].file);
        self.reveal_selected(tx);
    }

    /// A click on a snippet of line `n` that `mutants` cover, innermost first. It opens the innermost snippet's
    /// mutations; clicked again, it steps out to the span around that one, and after the last it closes.
    pub fn step_snippet(&mut self, mutants: &[usize], n: u32, tx: &mut Tx) {
        let span = |i: usize| self.model.mutants[i].span;
        let open = self.selected.map(span);
        let next = match open.and_then(|o| mutants.iter().rposition(|&i| span(i) == o)) {
            Some(last) => mutants.get(last + 1),
            None => mutants.first(),
        };
        self.selected = next.copied();
        // The mutations open under the span's first line, which a multi-line span may have scrolled away.
        if self.selected.is_some_and(|i| self.model.mutants[i].first_line() != n) {
            self.reveal_selected(tx);
        }
    }

    /// Opens the first file whose path has `part` in it, on its first survivor; false while there's no such file.
    fn open_show(&mut self, part: &str) -> bool {
        let Some(f) = self.model.files.iter().position(|f| f.path.contains(part)) else { return false };
        self.screen = Screen::File(f);
        self.selected = self.model.files[f]
            .mutants
            .iter()
            .copied()
            .find(|&m| self.model.mutants[m].status == gui_model::Status::Survived)
            .or(self.model.files[f].mutants.first().copied());
        true
    }

    fn reveal_selected(&self, tx: &mut Tx) {
        let line = self.selected.map_or(1, |m| self.model.mutants[m].first_line().max(1));
        tx.scroll_to_y(code::SCROLL_KEY, ((line as f32 - 8.0) * code::LINE_H).max(0.0));
    }

    /// Steps the appearance on (system, light, dark, system…), the window's own title bar with it.
    pub fn next_scheme(&mut self, tx: &mut Tx) {
        use rune::ColorScheme::{Dark, Light, System};
        self.scheme = match self.scheme {
            System => Light,
            Light => Dark,
            Dark => System,
        };
        tx.set_color_scheme(self.scheme);
    }

    pub fn abort(&mut self) {
        self.aborts = self.aborts.saturating_add(1);
        let mut out = std::io::stdout().lock();
        let _ = writeln!(out, "abort");
        let _ = out.flush();
    }

    fn take_lines(&mut self) -> bool {
        let Some(inbox) = &self.inbox else { return false };
        let (mut lines, mut bad, eof) = inbox.drain();
        if eof {
            let (last, more_bad, _) = inbox.drain();
            lines.extend(last);
            bad += more_bad;
        }
        let any = !lines.is_empty() || bad > 0 || eof;
        for line in lines {
            self.model.apply(line);
        }
        self.model.unread(bad);
        if any {
            self.last_line_t = self.frame_t;
        }
        if eof {
            if !self.model.finished() {
                self.model.eof();
            }
            self.inbox = None;
        }
        if let Some(part) = self.show.take()
            && !self.open_show(&part)
        {
            self.show = Some(part);
        }
        any
    }
}

struct Args {
    replay: Option<String>,
    demo: Option<usize>,
    speed: Option<f64>,
    at: Option<f64>,
    open: Option<String>,
}

fn args() -> Args {
    let extra = rune::extra_args();
    let mut a = Args { replay: None, demo: None, speed: None, at: None, open: None };
    let mut it = extra.iter();
    while let Some(flag) = it.next() {
        let mut value = || it.next().cloned().unwrap_or_default();
        match flag.as_str() {
            "--replay" => a.replay = Some(value()),
            "--demo" => a.demo = value().parse().ok(),
            "--speed" => a.speed = value().parse().ok(),
            "--until" => a.at = value().parse().ok(),
            "--show" => a.open = Some(value()),
            "--title" => {
                value();
            }
            "--help" | "-h" => {
                eprintln!(
                    "mutato-gui [--replay FILE | --demo N] [--speed X] [--until SECONDS] [--show PATH-PART]\n  with neither, reads the feed on stdin"
                );
                std::process::exit(0);
            }
            other => eprintln!("mutato-gui: ignoring {other}"),
        }
    }
    a
}

/// Loads `lines` straight into the model, up to feed time `until_ms`.
fn load(model: &mut RunModel, lines: impl IntoIterator<Item = gui_model::Line>, until_ms: f64) -> bool {
    for line in lines {
        if line.ms > until_ms {
            return false;
        }
        model.apply(line);
    }
    true
}

impl Gui {
    /// A window over `model` with no source of its own: what headless tests drive.
    pub fn over(model: RunModel) -> Gui {
        Gui {
            model,
            inbox: None,
            screen: Screen::Map,
            selected: None,
            speed: 0.0,
            last_line_t: 0.0,
            frame_t: 0.0,
            pulse: false,
            aborts: 0,
            live: false,
            peek: None,
            log: None,
            clock: String::new(),
            show: None,
            scheme: rune::ColorScheme::System,
        }
    }
}

fn init() -> Gui {
    let a = args();
    let mut gui = Gui::over(RunModel::new());
    gui.speed = a.speed.unwrap_or(1.0);
    let until = a.at.map_or(f64::INFINITY, |s| s * 1000.0);
    let instant = gui.speed == 0.0 || a.at.is_some();
    if let Some(n) = a.demo {
        if instant {
            if load(&mut gui.model, gui_model::demo::run(n), until) {
                gui.model.eof();
            }
            gui.speed = 0.0;
        } else {
            let inbox = Inbox::new();
            source::spawn_demo(n, inbox.clone(), gui.speed);
            gui.inbox = Some(inbox);
        }
    } else if let Some(path) = a.replay {
        match std::fs::File::open(&path) {
            Ok(file) if instant => {
                use std::io::BufRead;
                // As the inbox does: a line that isn't one (bad JSON, bad UTF-8) is counted and passed over, and a
                // read that fails stops the replay with what it had.
                let bad = std::cell::Cell::new(0u32);
                let failed = std::cell::Cell::new(None);
                let lines = std::io::BufReader::new(file)
                    .lines()
                    .map_while(|l| match l {
                        Ok(l) => Some(Some(l)),
                        Err(e) if e.kind() == std::io::ErrorKind::InvalidData => {
                            bad.set(bad.get() + 1);
                            Some(None)
                        }
                        Err(e) => {
                            failed.set(Some(e));
                            None
                        }
                    })
                    .flatten()
                    .filter_map(|l| match gui_model::parse_line(&l) {
                        Ok(line) => line,
                        Err(_) => {
                            bad.set(bad.get() + 1);
                            None
                        }
                    });
                if load(&mut gui.model, lines, until) {
                    gui.model.eof();
                }
                gui.model.unread(bad.get());
                if let Some(e) = failed.take() {
                    gui.model.note(gui.model.now_ms, &format!("reading {path} stopped: {e}"), true);
                }
                gui.speed = 0.0;
            }
            Ok(file) => {
                let inbox = Inbox::new();
                source::spawn_reader(std::io::BufReader::new(file), inbox.clone(), Some(gui.speed));
                gui.inbox = Some(inbox);
            }
            Err(e) => {
                gui.model.note(0.0, &format!("can't read {path}: {e}"), true);
                gui.model.cut_off = true;
            }
        }
    } else {
        let inbox = Inbox::new();
        source::spawn_reader(std::io::BufReader::new(std::io::stdin()), inbox.clone(), None);
        gui.inbox = Some(inbox);
        gui.live = true;
        ignore_terminal_interrupt();
        gui.speed = 1.0;
    }
    if let Some(part) = a.open
        && !gui.open_show(&part)
        && gui.inbox.is_some()
    {
        gui.show = Some(part);
    }
    gui
}

/// Live, the window shares mutato's process group, so a Ctrl-C in the terminal reaches it too. That Ctrl-C is
/// mutato's to act on (it aborts the run and says so on the feed); the window stays up to show how it ended.
fn ignore_terminal_interrupt() {
    #[cfg(unix)]
    // SAFETY: setting a signal's disposition to SIG_IGN installs no handler code.
    unsafe {
        libc::signal(libc::SIGINT, libc::SIG_IGN);
    }
}

fn setup(s: &mut Gui, waker: Waker) {
    if let Some(inbox) = &s.inbox {
        source::spawn_waker(inbox.clone(), Duration::from_millis(16), move || waker());
    }
}

fn poll(s: &mut Gui, t: f64, _: &mut Tx) -> bool {
    s.frame_t = t;
    let fed = s.take_lines();
    let running =
        s.model.sweeping || !s.model.cold_running.is_empty() || s.model.lanes.iter().any(|l| l.mutant.is_some());
    let pulse = running && (t * 2.5) as i64 % 2 == 0;
    let ticked = pulse != s.pulse;
    s.pulse = pulse;
    // The clock moves between lines too (a long build says nothing for a while), to the tenth it shows; once the
    // run is over `now_ms` stands still, and so does this.
    let clock = theme::duration(s.now_ms());
    let moved = clock != s.clock;
    if moved {
        s.clock = clock;
    }
    fed || ticked || moved
}

fn on_key(s: &mut Gui, key: &KeyEvent, _: &mut Tx) -> bool {
    if key.key == Key::Escape && s.log.take().is_some() {
        return true;
    }
    if key.key == Key::Escape && s.screen != Screen::Map {
        s.screen = Screen::Map;
        return true;
    }
    false
}

fn view(s: &Gui, cx: &mut Cx<Gui>) -> El {
    theme::use_scheme(s.scheme, cx.system_dark());
    let t = theme::p();
    cx.caption_color(t.fg);
    let main = match s.screen {
        Screen::Map => map::map(s),
        Screen::File(f) => code::file(s, f),
    };
    col()
        .key("app")
        .w_full()
        .h_full()
        .fill(t.bg)
        .child(chrome::header(s, cx.chrome_insets()))
        .child(
            row()
                .key("body")
                .w_full()
                .grow(1.0)
                .min_h(0.0)
                .child(col().key("main").grow(1.0).min_w(0.0).h_full().child(main))
                .child(side::side(s)),
        )
        .children(log::drawer(s))
        .child(log::bar(s))
        .children(log::card(s))
}

fn main() {
    let title: &'static str = "mutato";
    App::new(AppSpec {
        setup: Some(setup),
        poll: Some(poll),
        on_key: Some(on_key),
        min_size: Some((720.0, 480.0)),
        ..AppSpec::new(title, (1280.0, 820.0), init, view)
    })
    .titlebar(rune::Titlebar::new(chrome::TITLEBAR_H))
    .run();
}
