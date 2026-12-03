//! What the window shows, folded from the feed: phases, the mutant catalog grouped by file, what each lane is
//! running, and every mutant's status. Everything here is plain data with no Rune in it, so it's tested with
//! recorded feeds and no window.

use std::collections::{BTreeMap, HashMap};

use crate::feed::{ColdState, Event, Line, PhaseState, Route, Status, WarmState};
use crate::notes::{self, Note, Stage};

/// The most warm lanes the model holds. A lane is a worker process, and a run has one per core or so; a feed naming
/// a lane past this is broken (or hand-made), and growing a table to fit it would cost more than the feed itself.
pub const MAX_LANES: usize = 4096;

/// What is running a mutant right now.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum Runner {
    Lane(u32),
    Cold,
}

#[derive(Clone, Debug)]
pub struct Mutant {
    pub id: i64,
    /// Index into [`RunModel::files`]; the unmapped bucket is a file too.
    pub file: usize,
    pub span: Option<[u32; 4]>,
    pub op: String,
    pub symbol: String,
    pub replacement: Option<String>,
    pub route: Route,
    pub data: bool,
    pub location: Option<String>,
    pub status: Status,
    pub running: Option<Runner>,
    /// Feed time the current run started, while `running` is set.
    pub since_ms: f64,
    /// Whether its full-suite cold run has started.
    pub cold_suite: bool,
    pub covering: Option<u32>,
    pub killed_by: Option<String>,
    pub detail: Option<String>,
    pub coop: bool,
    pub hard: bool,
    /// Set once `verdicts` named it: nothing streamed after overrides that.
    pub settled: bool,
}

impl Mutant {
    pub fn first_line(&self) -> u32 {
        self.span.map_or(0, |s| s[0])
    }
}

#[derive(Clone, Debug, Default)]
pub struct File {
    /// Relative to the catalog root, `/`-separated.
    pub path: String,
    /// The path up to and including its last `/` ("" at the root).
    pub dir: String,
    pub name: String,
    pub lang: String,
    pub text: String,
    /// Byte offset where each line starts (line 1 is index 0).
    pub line_starts: Vec<usize>,
    /// Its mutants, in source order.
    pub mutants: Vec<usize>,
    /// Line → its mutants (a mutant appears on its first line).
    pub by_line: BTreeMap<u32, Vec<usize>>,
    /// The most mutants any one line has: how wide the source view's gutter must be for every line's markers.
    pub widest_line: usize,
    /// Bumped whenever one of its mutants changes: the view's memo key.
    pub version: u64,
    /// The bucket for mutants with no source mapping.
    pub unmapped: bool,
}

impl File {
    pub fn line_count(&self) -> usize {
        self.line_starts.len()
    }

    /// Line `n` (1-based) without its newline, or "" past the end.
    pub fn line(&self, n: u32) -> &str {
        let i = n as usize;
        if i == 0 || i > self.line_starts.len() {
            return "";
        }
        let start = self.line_starts[i - 1];
        let end = self.line_starts.get(i).map_or(self.text.len(), |&e| e.saturating_sub(1));
        self.text[start..end.max(start)].trim_end_matches('\n')
    }

    /// The byte range of `span` that falls on line `n`, within that line's text: the start column on the
    /// first line, the end column on the last, and the whole line in between.
    pub fn span_on_line(&self, span: [u32; 4], n: u32) -> Option<(usize, usize)> {
        let [l1, c1, l2, c2] = span;
        if n < l1 || n > l2 {
            return None;
        }
        let line = self.line(n);
        let start = if n == l1 { utf16_col_to_byte(line, c1) } else { indent(line) };
        let end = if n == l2 { utf16_col_to_byte(line, c2) } else { line.len() };
        (end > start).then_some((start, end))
    }
}

fn indent(line: &str) -> usize {
    line.len() - line.trim_start().len()
}

/// A 1-based UTF-16 column (as Roslyn's line positions count, plus one) as a byte offset into `line`, clamped
/// to its length.
pub fn utf16_col_to_byte(line: &str, col: u32) -> usize {
    let mut units = 1u32;
    for (i, ch) in line.char_indices() {
        if units >= col {
            return i;
        }
        units += ch.len_utf16() as u32;
    }
    line.len()
}

#[derive(Clone, Debug, PartialEq)]
pub struct Chip {
    pub name: String,
    pub state: PhaseState,
    pub detail: Option<String>,
}

#[derive(Clone, Debug, Default)]
pub struct Lane {
    pub mutant: Option<usize>,
    pub respawns: u32,
    /// Feed time of its last respawn.
    pub respawned_ms: Option<f64>,
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Summary {
    pub score: Option<f64>,
    pub killed: u64,
    pub survived: u64,
    pub timeout: u64,
    pub no_coverage: u64,
    pub compile_error: u64,
    pub pending: u64,
}

/// Mutant counts by what the map shows for them.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Tally {
    pub pending: usize,
    pub running: usize,
    pub killed: usize,
    pub survived: usize,
    pub timeout: usize,
    pub no_coverage: usize,
    pub compile_error: usize,
}

impl Tally {
    pub fn total(&self) -> usize {
        self.pending + self.running + self.decided()
    }

    pub fn decided(&self) -> usize {
        self.killed + self.survived + self.timeout + self.no_coverage + self.compile_error
    }

    /// Killed and timed-out over everything scored, as a percentage; None before anything is.
    pub fn score(&self) -> Option<f64> {
        let scored = self.killed + self.timeout + self.survived + self.no_coverage;
        (scored > 0).then(|| (self.killed + self.timeout) as f64 * 100.0 / scored as f64)
    }

    fn add(&mut self, m: &Mutant) {
        if m.running.is_some() {
            self.running += 1;
            return;
        }
        match m.status {
            Status::Pending | Status::Unknown => self.pending += 1,
            Status::Killed => self.killed += 1,
            Status::Survived => self.survived += 1,
            Status::Timeout => self.timeout += 1,
            Status::NoCoverage => self.no_coverage += 1,
            Status::CompileError => self.compile_error += 1,
        }
    }
}

#[derive(Clone, Debug, Default)]
pub struct RunModel {
    pub schema: u32,
    pub version: Option<String>,
    pub title: String,
    pub phases: Vec<Chip>,
    pub build: Option<(u32, u32, Option<String>)>,
    pub coverage: Option<(u64, u64)>,
    /// green, passed, failed, cases.
    pub baseline: Option<(bool, u64, u64, u64)>,
    /// name, index, count, stage.
    pub suite: Option<(String, u32, u32, String)>,
    pub root: String,
    pub files: Vec<File>,
    pub mutants: Vec<Mutant>,
    pub index: HashMap<i64, usize>,
    pub lanes: Vec<Lane>,
    pub cold_slots: u32,
    /// Cold mutants running now, in the order they started.
    pub cold_running: Vec<usize>,
    pub cold_queued: u64,
    pub sweeping: bool,
    /// The last time-left estimate and the feed time it was given.
    pub eta: Option<(f64, f64)>,
    pub notes: Vec<Note>,
    /// The part of the run in progress, which the next note belongs to.
    pub stage: Stage,
    pub summary: Option<Summary>,
    pub exit_code: Option<i32>,
    /// The feed ended without `end`: the run died, or the pipe broke.
    pub cut_off: bool,
    /// The latest feed time seen.
    pub now_ms: f64,
    pub hard_kills: u32,
    pub respawns: u32,
    /// Lines that didn't parse.
    pub bad_lines: u32,
    /// Bumped on every applied line.
    pub generation: u64,
}

impl RunModel {
    pub fn new() -> RunModel {
        RunModel::default()
    }

    pub fn catalog_known(&self) -> bool {
        !self.mutants.is_empty() || self.phases.iter().any(|p| p.name == "mutants")
    }

    pub fn finished(&self) -> bool {
        self.exit_code.is_some() || self.cut_off
    }

    pub fn tally(&self) -> Tally {
        let mut t = Tally::default();
        for m in self.mutants.iter().filter(|m| !m.data) {
            t.add(m);
        }
        t
    }

    pub fn file_tally(&self, file: usize) -> Tally {
        let mut t = Tally::default();
        for &i in &self.files[file].mutants {
            t.add(&self.mutants[i]);
        }
        t
    }

    pub fn mutant_by_id(&self, id: i64) -> Option<usize> {
        self.index.get(&id).copied()
    }

    /// The feed is over: what isn't settled by now never will be.
    pub fn eof(&mut self) {
        if self.exit_code.is_none() {
            self.cut_off = true;
        }
        let running: Vec<usize> =
            self.mutants.iter().enumerate().filter(|(_, m)| m.running.is_some()).map(|(i, _)| i).collect();
        for i in running {
            self.mutants[i].running = None;
            self.touch(i);
        }
        for lane in &mut self.lanes {
            lane.mutant = None;
        }
        self.cold_running.clear();
        // Nothing is sweeping or queued once the feed is over, whatever it last said.
        self.sweeping = false;
        self.cold_queued = 0;
        self.generation += 1;
    }

    pub fn apply(&mut self, line: Line) {
        self.now_ms = self.now_ms.max(line.ms);
        self.generation += 1;
        let ms = line.ms;
        match line.event {
            Event::Hello { schema, version, title, lanes, cold_slots } => {
                self.schema = schema;
                self.version = version;
                if let Some(t) = title {
                    self.title = t;
                }
                if lanes > 0 {
                    self.ensure_lane(lanes - 1);
                }
                self.cold_slots = cold_slots;
            }
            Event::Phase { name, state, detail } => {
                if state == PhaseState::Start {
                    self.stage = match name.as_str() {
                        "coverage" | "recheck" => Stage::Coverage,
                        "sweep" => Stage::Sweep,
                        "report" => Stage::Report,
                        _ => self.stage,
                    };
                }
                self.sweeping = (name == "sweep" && state == PhaseState::Start) || (self.sweeping && name != "sweep");
                match self.phases.iter_mut().find(|p| p.name == name) {
                    Some(p) => {
                        p.state = state;
                        if detail.is_some() {
                            p.detail = detail;
                        }
                    }
                    None => self.phases.push(Chip { name, state, detail }),
                }
            }
            Event::Build { done, total, project } => self.build = Some((done, total, project)),
            Event::Catalog { root, files, mutants } => self.catalog(root, files, mutants),
            Event::Suite { name, index, count, stage } => {
                self.suite = Some((name, index, count, stage.unwrap_or_default()))
            }
            Event::Coverage { done, total } => self.coverage = Some((done, total)),
            Event::Covered { uncovered, covering } => {
                for (id, n) in covering {
                    if let Some(i) = id.parse().ok().and_then(|id| self.mutant_by_id(id)) {
                        let m = &mut self.mutants[i];
                        m.covering = Some(n);
                        // Another suite reached what an earlier one didn't: it's no longer uncovered.
                        if n > 0 && m.status == Status::NoCoverage && !m.settled && m.running.is_none() {
                            m.status = Status::Pending;
                            self.touch(i);
                        }
                    }
                }
                for id in uncovered {
                    if let Some(i) = self.mutant_by_id(id) {
                        let m = &mut self.mutants[i];
                        if !m.settled && m.running.is_none() && !m.status.is_final() {
                            m.status = Status::NoCoverage;
                            m.covering = Some(0);
                            self.touch(i);
                        }
                    }
                }
            }
            Event::Baseline { green, passed, failed, cases } => self.baseline = Some((green, passed, failed, cases)),
            Event::Sweep { cold, .. } => {
                self.sweeping = true;
                self.cold_queued = cold;
            }
            Event::Warm { lane, id, state, status, coop, hard } => self.warm(ms, lane, id, state, status, coop, hard),
            Event::Respawn { lane } => {
                if !self.ensure_lane(lane) {
                    return;
                }
                let l = &mut self.lanes[lane as usize];
                l.respawns += 1;
                l.respawned_ms = Some(ms);
                self.respawns += 1;
            }
            Event::Cold { id, state, status } => self.cold(ms, id, state, status),
            Event::Eta { left_ms } => self.eta = Some((left_ms, ms)),
            Event::Note { text, warn } => self.note(ms, &text, warn),
            Event::Verdicts { mutants } => {
                for v in mutants {
                    let Some(i) = self.mutant_by_id(v.id) else { continue };
                    self.stop(i);
                    let m = &mut self.mutants[i];
                    m.status = v.status;
                    m.settled = true;
                    if v.killed_by.is_some() {
                        m.killed_by = v.killed_by;
                    }
                    if let Some(d) = v.detail.or(v.reason) {
                        m.detail = Some(d);
                    }
                    self.touch(i);
                }
            }
            Event::Summary { score, killed, survived, timeout, no_coverage, compile_error, pending } => {
                self.summary = Some(Summary { score, killed, survived, timeout, no_coverage, compile_error, pending });
            }
            Event::End { exit_code } => {
                self.exit_code = Some(exit_code);
                self.sweeping = false;
                self.eof();
                self.cut_off = false;
            }
            Event::Unknown => {}
        }
    }

    /// Takes one of the run's lines. A continuation line joins the note above it.
    pub fn note(&mut self, ms: f64, text: &str, warn: bool) {
        match self.notes.last_mut() {
            Some(last) if notes::is_continuation(text) => {
                last.more.push(text.trim().to_string());
                last.warn |= warn;
            }
            _ => self.notes.push(Note::parse(ms, self.stage, text, warn)),
        }
    }

    /// Counts `n` more feed lines that didn't parse, in a single warning.
    pub fn unread(&mut self, n: u32) {
        if n == 0 {
            return;
        }
        self.bad_lines += n;
        self.generation += 1;
        let head =
            format!("{} feed line{} couldn't be read", self.bad_lines, if self.bad_lines == 1 { "" } else { "s" });
        match self.notes.iter_mut().find(|n| n.topic == "gui" && n.head.contains("feed line")) {
            Some(note) => note.head = head,
            None => self.notes.push(Note {
                ms: self.now_ms,
                stage: self.stage,
                topic: "gui".into(),
                head,
                rest: String::new(),
                more: Vec::new(),
                warn: true,
            }),
        }
    }

    /// Grows the lane table to hold `lane`, or says no for an index past [`MAX_LANES`].
    fn ensure_lane(&mut self, lane: u32) -> bool {
        let need = lane as usize + 1;
        if need > MAX_LANES {
            return false;
        }
        if self.lanes.len() < need {
            self.lanes.resize_with(need, Lane::default);
        }
        true
    }

    fn touch(&mut self, i: usize) {
        let f = self.mutants[i].file;
        self.files[f].version += 1;
    }

    /// Takes mutant `i` off whatever was running it.
    fn stop(&mut self, i: usize) {
        match self.mutants[i].running.take() {
            Some(Runner::Lane(l)) => {
                if let Some(lane) = self.lanes.get_mut(l as usize)
                    && lane.mutant == Some(i)
                {
                    lane.mutant = None;
                }
            }
            Some(Runner::Cold) => self.cold_running.retain(|&c| c != i),
            None => {}
        }
        self.mutants[i].cold_suite = false;
    }

    #[allow(clippy::too_many_arguments)]
    fn warm(&mut self, ms: f64, lane: u32, id: i64, state: WarmState, status: Option<Status>, coop: bool, hard: bool) {
        let Some(i) = self.mutant_by_id(id) else { return };
        if !self.ensure_lane(lane) {
            return;
        }
        match state {
            WarmState::Start => {
                if let Some(prev) = self.lanes[lane as usize].mutant.take() {
                    // A start without the last one's done: that run is over, whatever it decided.
                    self.mutants[prev].running = None;
                    self.touch(prev);
                }
                self.stop(i);
                let m = &mut self.mutants[i];
                m.running = Some(Runner::Lane(lane));
                m.since_ms = ms;
                self.lanes[lane as usize].mutant = Some(i);
            }
            WarmState::Done => {
                self.stop(i);
                let m = &mut self.mutants[i];
                if !m.settled
                    && let Some(s) = status
                {
                    m.status = s;
                }
                m.coop = coop;
                m.hard = hard;
                if hard {
                    self.hard_kills += 1;
                }
            }
            WarmState::Requeue => {
                self.stop(i);
                let m = &mut self.mutants[i];
                if !m.settled {
                    m.status = Status::Pending;
                }
            }
            WarmState::Unknown => return,
        }
        self.touch(i);
    }

    fn cold(&mut self, ms: f64, id: i64, state: ColdState, status: Option<Status>) {
        let Some(i) = self.mutant_by_id(id) else { return };
        match state {
            ColdState::Queue => self.cold_queued += 1,
            ColdState::Start => {
                self.stop(i);
                self.cold_queued = self.cold_queued.saturating_sub(1);
                let m = &mut self.mutants[i];
                m.running = Some(Runner::Cold);
                m.since_ms = ms;
                self.cold_running.push(i);
            }
            ColdState::Suite => self.mutants[i].cold_suite = true,
            ColdState::Done => {
                self.stop(i);
                let m = &mut self.mutants[i];
                if !m.settled
                    && let Some(s) = status
                {
                    m.status = s;
                }
            }
            ColdState::Unknown => return,
        }
        self.touch(i);
    }

    fn catalog(&mut self, root: String, entries: Vec<crate::feed::FileEntry>, mutants: Vec<crate::feed::MutantEntry>) {
        self.root = root;
        // Files in path order, so a folder's files sit together; `order[i]` is where catalog file i went.
        let mut sorted: Vec<(usize, crate::feed::FileEntry)> = entries.into_iter().enumerate().collect();
        sorted.sort_by(|a, b| a.1.path.cmp(&b.1.path));
        let mut order = vec![0usize; sorted.len()];
        self.files = sorted
            .into_iter()
            .enumerate()
            .map(|(new, (old, e))| {
                order[old] = new;
                file_from(e)
            })
            .collect();
        // Folders read from the deepest one every file shares: a target's files all sit under `src/X/`.
        let shared = common_dir(self.files.iter().map(|f| f.dir.as_str()));
        if !shared.is_empty() {
            for f in &mut self.files {
                f.dir = f.dir[shared.len()..].to_string();
            }
        }
        let unmapped = if mutants.iter().any(|m| m.file < 0 || m.file as usize >= order.len()) {
            self.files.push(File {
                path: "(unmapped)".into(),
                name: "(unmapped)".into(),
                unmapped: true,
                line_starts: vec![0],
                ..File::default()
            });
            Some(self.files.len() - 1)
        } else {
            None
        };
        self.mutants = mutants
            .into_iter()
            .map(|e| {
                let file = usize::try_from(e.file).ok().and_then(|f| order.get(f).copied()).or(unmapped).unwrap_or(0);
                Mutant {
                    id: e.id,
                    file,
                    span: e.span,
                    op: e.op,
                    symbol: e.symbol,
                    replacement: e.replacement,
                    route: e.route,
                    data: e.data,
                    location: e.location,
                    status: Status::Pending,
                    running: None,
                    since_ms: 0.0,
                    cold_suite: false,
                    covering: None,
                    killed_by: None,
                    detail: None,
                    coop: false,
                    hard: false,
                    settled: false,
                }
            })
            .collect();
        self.index = self.mutants.iter().enumerate().map(|(i, m)| (m.id, i)).collect();
        for (i, m) in self.mutants.iter().enumerate() {
            let f = &mut self.files[m.file];
            f.mutants.push(i);
            f.by_line.entry(m.first_line()).or_default().push(i);
        }
        let mutants = &self.mutants;
        for f in &mut self.files {
            f.widest_line = f.by_line.values().map(Vec::len).max().unwrap_or(0);
            f.mutants.sort_by_key(|&i| (mutants[i].span.map(|s| (s[0], s[1])), mutants[i].id));
        }
    }
}

fn file_from(e: crate::feed::FileEntry) -> File {
    let path = e.path.replace('\\', "/");
    let (dir, name) = match path.rfind('/') {
        Some(at) => (path[..=at].to_string(), path[at + 1..].to_string()),
        None => (String::new(), path.clone()),
    };
    let text = e.text.replace("\r\n", "\n");
    let mut line_starts = vec![0];
    line_starts.extend(text.match_indices('\n').map(|(i, _)| i + 1));
    if line_starts.len() > 1 && *line_starts.last().unwrap() == text.len() {
        line_starts.pop();
    }
    File { path, dir, name, lang: e.lang, text, line_starts, ..File::default() }
}

/// The longest `/`-ended prefix every dir in `dirs` starts with.
fn common_dir<'a>(mut dirs: impl Iterator<Item = &'a str>) -> String {
    let Some(first) = dirs.next() else { return String::new() };
    let mut shared = first.to_string();
    for d in dirs {
        while !d.starts_with(&shared) {
            shared.pop();
            match shared.rfind('/') {
                Some(at) => shared.truncate(at + 1),
                None => shared.clear(),
            }
        }
    }
    shared
}

/// Columns for a file's tile of `n` cells: roughly three wide for every one tall, so small files stay a
/// strip and big ones a block.
pub fn tile_cols(n: usize) -> usize {
    ((n as f64 * 3.2).sqrt().ceil() as usize).clamp(6, 48)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::feed::parse_line;

    fn feed(model: &mut RunModel, lines: &str) {
        for l in lines.lines() {
            if let Some(line) = parse_line(l).unwrap() {
                model.apply(line);
            }
        }
    }

    const CATALOG: &str = r#"{"ev":"hello","ms":0,"schema":1,"title":"T","lanes":2,"cold_slots":1}
{"ev":"catalog","ms":1,"root":"/r","files":[{"path":"b/Z.cs","lang":"csharp","text":"class Z\n{\n    int x = 1 + 2;\n}\n"},{"path":"a/A.cs","lang":"csharp","text":"a\r\nb\r\n"}],"mutants":[{"id":10,"file":0,"span":[3,13,3,18],"op":"Arithmetic","symbol":"+ -> -","replacement":"1 - 2","route":"warm"},{"id":11,"file":1,"span":[1,1,1,2],"op":"X","route":"cold"},{"id":12,"file":-1,"op":"IL","route":"warm","location":"T.M"}]}"#;

    #[test]
    fn the_catalog_sorts_files_and_buckets_the_unmapped() {
        let mut m = RunModel::new();
        feed(&mut m, CATALOG);
        let names: Vec<&str> = m.files.iter().map(|f| f.path.as_str()).collect();
        assert_eq!(names, ["a/A.cs", "b/Z.cs", "(unmapped)"]);
        assert_eq!(m.mutants[m.mutant_by_id(10).unwrap()].file, 1);
        assert_eq!(m.mutants[m.mutant_by_id(11).unwrap()].file, 0);
        assert_eq!(m.mutants[m.mutant_by_id(12).unwrap()].file, 2);
        assert_eq!(m.files[0].line(2), "b", "CRLF becomes LF");
        assert_eq!(m.files[1].line(3), "    int x = 1 + 2;");
        assert_eq!(m.files[1].dir, "b/", "a and b share nothing, so b keeps its folder");
        assert_eq!(common_dir(["src/P/a/", "src/P/", "src/P/b/c/"].into_iter()), "src/P/");
        assert_eq!(common_dir(["x/", "y/"].into_iter()), "");
        assert_eq!(m.files[1].name, "Z.cs");
        assert_eq!(m.lanes.len(), 2);
    }

    #[test]
    fn spans_map_to_bytes_on_their_lines() {
        let mut m = RunModel::new();
        feed(&mut m, CATALOG);
        let f = &m.files[1];
        assert_eq!(f.span_on_line([3, 13, 3, 18], 3), Some((12, 17)));
        assert_eq!(&f.line(3)[12..17], "1 + 2");
        assert_eq!(f.span_on_line([2, 1, 3, 9], 3), Some((4, 8)), "a span's last line runs from the indent");
        assert_eq!(f.span_on_line([3, 13, 3, 18], 2), None);
        assert_eq!(utf16_col_to_byte("é😀x", 4), "é😀".len(), "a surrogate pair is two columns");
    }

    #[test]
    fn a_warm_mutant_runs_then_settles_and_a_requeue_undoes_it() {
        let mut m = RunModel::new();
        feed(&mut m, CATALOG);
        let i = m.mutant_by_id(10).unwrap();
        let v0 = m.files[1].version;
        feed(&mut m, r#"{"ev":"warm","ms":5,"lane":1,"id":10,"state":"start"}"#);
        assert_eq!(m.mutants[i].running, Some(Runner::Lane(1)));
        assert_eq!(m.lanes[1].mutant, Some(i));
        assert!(m.files[1].version > v0);
        assert_eq!(m.tally().running, 1);
        feed(&mut m, r#"{"ev":"warm","ms":9,"lane":1,"id":10,"state":"done","status":"killed"}"#);
        assert_eq!(m.mutants[i].status, Status::Killed);
        assert_eq!(m.lanes[1].mutant, None);
        feed(&mut m, r#"{"ev":"warm","ms":9,"lane":1,"id":10,"state":"requeue"}"#);
        assert_eq!(m.mutants[i].status, Status::Pending);
    }

    #[test]
    fn a_lane_that_starts_again_without_a_done_drops_the_old_run() {
        let mut m = RunModel::new();
        feed(&mut m, CATALOG);
        feed(
            &mut m,
            r#"{"ev":"warm","ms":5,"lane":0,"id":10,"state":"start"}
{"ev":"warm","ms":6,"lane":0,"id":12,"state":"start"}"#,
        );
        assert_eq!(m.mutants[m.mutant_by_id(10).unwrap()].running, None);
        assert_eq!(m.tally().running, 1);
    }

    #[test]
    fn cold_runs_track_their_slots_and_verdicts_have_the_last_word() {
        let mut m = RunModel::new();
        feed(&mut m, CATALOG);
        let i = m.mutant_by_id(11).unwrap();
        feed(
            &mut m,
            r#"{"ev":"sweep","ms":3,"warm":1,"no_coverage":0,"cold":1}
{"ev":"cold","ms":4,"id":11,"state":"start"}
{"ev":"cold","ms":5,"id":11,"state":"suite"}"#,
        );
        assert_eq!(m.cold_running, vec![i]);
        assert_eq!(m.cold_queued, 0);
        assert!(m.mutants[i].cold_suite);
        feed(
            &mut m,
            r#"{"ev":"cold","ms":8,"id":11,"state":"done","status":"survived"}
{"ev":"verdicts","ms":9,"mutants":[{"id":11,"status":"killed","killed_by":"T.Kills"}]}
{"ev":"cold","ms":10,"id":11,"state":"done","status":"survived"}"#,
        );
        assert!(m.cold_running.is_empty());
        assert_eq!(m.mutants[i].status, Status::Killed);
        assert_eq!(m.mutants[i].killed_by.as_deref(), Some("T.Kills"));
    }

    #[test]
    fn uncovered_mutants_show_until_something_runs_them() {
        let mut m = RunModel::new();
        feed(&mut m, CATALOG);
        feed(&mut m, r#"{"ev":"covered","ms":3,"uncovered":[10],"covering":{"11":4}}"#);
        assert_eq!(m.mutants[m.mutant_by_id(10).unwrap()].status, Status::NoCoverage);
        assert_eq!(m.mutants[m.mutant_by_id(11).unwrap()].covering, Some(4));
        assert_eq!(m.tally().no_coverage, 1);
        // A later suite reaches it: no longer uncovered.
        feed(&mut m, r#"{"ev":"covered","ms":4,"uncovered":[],"covering":{"10":2}}"#);
        assert_eq!(m.mutants[m.mutant_by_id(10).unwrap()].status, Status::Pending);
        assert_eq!(m.tally().no_coverage, 0);
    }

    #[test]
    fn lanes_grow_as_named_but_never_past_the_cap() {
        let mut m = RunModel::new();
        feed(&mut m, r#"{"ev":"hello","ms":0,"schema":1,"version":"x","lanes":0,"cold_slots":1}"#);
        assert!(m.lanes.is_empty());
        feed(&mut m, CATALOG);
        feed(&mut m, r#"{"ev":"warm","ms":5,"lane":2,"id":10,"state":"start"}"#);
        assert_eq!(m.lanes.len(), 3);
        feed(&mut m, r#"{"ev":"warm","ms":6,"lane":4000000000,"id":12,"state":"start"}"#);
        feed(&mut m, r#"{"ev":"respawn","ms":7,"lane":4000000000}"#);
        assert_eq!(m.lanes.len(), 3);
    }

    #[test]
    fn a_feed_cut_off_mid_run_leaves_nothing_running() {
        let mut m = RunModel::new();
        feed(&mut m, CATALOG);
        feed(&mut m, r#"{"ev":"warm","ms":5,"lane":0,"id":10,"state":"start"}"#);
        feed(&mut m, r#"{"ev":"sweep","ms":6,"warm":1,"no_coverage":0,"cold":2}"#);
        m.eof();
        assert!(m.cut_off);
        assert_eq!(m.tally().running, 0);
        assert!(!m.sweeping);
        assert_eq!(m.cold_queued, 0);
        let mut done = RunModel::new();
        feed(&mut done, CATALOG);
        feed(&mut done, r#"{"ev":"end","ms":9,"exit_code":3}"#);
        assert!(!done.cut_off);
        assert_eq!(done.exit_code, Some(3));
    }

    #[test]
    fn phases_keep_first_seen_order_and_their_last_detail() {
        let mut m = RunModel::new();
        feed(
            &mut m,
            r#"{"ev":"phase","ms":1,"name":"build","state":"start"}
{"ev":"phase","ms":2,"name":"host","state":"done","detail":"MTP"}
{"ev":"phase","ms":3,"name":"build","state":"done","detail":"12.4s"}"#,
        );
        let names: Vec<&str> = m.phases.iter().map(|p| p.name.as_str()).collect();
        assert_eq!(names, ["build", "host"]);
        assert_eq!(m.phases[0].state, PhaseState::Done);
        assert_eq!(m.phases[0].detail.as_deref(), Some("12.4s"));
    }

    #[test]
    fn notes_file_under_the_stage_they_came_from_and_continuations_join_them() {
        let mut m = RunModel::new();
        feed(
            &mut m,
            r#"{"ev":"note","ms":1,"text":"  build up-to-date in 1s"}
{"ev":"phase","ms":2,"name":"coverage","state":"start"}
{"ev":"note","ms":3,"text":"  ! --recheck: the suite is not idempotent","warn":true}
{"ev":"note","ms":3,"text":"    Fix the shared state"}
{"ev":"note","ms":3,"text":"  build up-to-date in 2s"}
{"ev":"note","ms":3,"text":"    but a warning under it","warn":true}
{"ev":"phase","ms":4,"name":"sweep","state":"start"}
{"ev":"note","ms":5,"text":"  replay    : 2 kill(s)"}"#,
        );
        m.unread(1);
        m.unread(2);
        let got: Vec<_> = m.notes.iter().map(|n| (n.stage, n.topic.as_str(), n.warn, n.more.len())).collect();
        assert_eq!(
            got,
            [
                (Stage::Setup, "build", false, 0),
                (Stage::Coverage, "recheck", true, 1),
                (Stage::Coverage, "build", true, 1),
                (Stage::Sweep, "replay", false, 0),
                (Stage::Sweep, "gui", true, 0),
            ]
        );
        assert_eq!(m.notes[4].head, "3 feed lines couldn't be read");
    }

    #[test]
    fn score_counts_timeouts_as_kills_and_skips_data_mutants() {
        let t = Tally { killed: 6, timeout: 2, survived: 1, no_coverage: 1, ..Tally::default() };
        assert_eq!(t.score(), Some(80.0));
        assert_eq!(Tally::default().score(), None);
    }

    #[test]
    fn tiles_are_wider_than_tall() {
        assert_eq!(tile_cols(1), 6);
        assert!(tile_cols(100) * tile_cols(100) / 3 >= 100 / 3);
        assert_eq!(tile_cols(100_000), 48);
    }
}
