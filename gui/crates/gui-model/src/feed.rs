//! The GUI feed, schema 1: one JSON object per line (`docs/run-gui/FEED.md`). Unknown events and unknown
//! fields are ignored, so the writer can add data without a lockstep release.

use std::collections::HashMap;

use serde::Deserialize;

/// The schema this reader was written against. A `hello` with a larger one is still read, best effort.
pub const SCHEMA: u32 = 1;

/// One line of the feed: when it happened (milliseconds since `hello`) and what.
#[derive(Clone, Debug, PartialEq)]
pub struct Line {
    pub ms: f64,
    pub event: Event,
}

/// Why a line couldn't be read.
#[derive(Debug)]
pub struct ParseError(pub String);

impl std::fmt::Display for ParseError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

/// Reads one feed line. A blank line is `Ok(None)`; an event this reader doesn't know is
/// `Event::Unknown`, never an error.
pub fn parse_line(line: &str) -> Result<Option<Line>, ParseError> {
    let line = line.trim();
    if line.is_empty() {
        return Ok(None);
    }
    let value: serde_json::Value = serde_json::from_str(line).map_err(|e| ParseError(e.to_string()))?;
    let ms = value.get("ms").and_then(serde_json::Value::as_f64).unwrap_or(0.0);
    let event = Event::deserialize(value).map_err(|e| ParseError(e.to_string()))?;
    Ok(Some(Line { ms, event }))
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Status {
    #[default]
    Pending,
    Killed,
    Survived,
    NoCoverage,
    Timeout,
    CompileError,
    /// A status a newer writer knows and this reader doesn't: shown as pending.
    #[serde(other)]
    Unknown,
}

impl Status {
    /// Whether this is a verdict rather than "not decided yet".
    pub fn is_final(self) -> bool {
        !matches!(self, Status::Pending | Status::Unknown)
    }

    pub fn label(self) -> &'static str {
        match self {
            Status::Pending | Status::Unknown => "pending",
            Status::Killed => "killed",
            Status::Survived => "survived",
            Status::NoCoverage => "no coverage",
            Status::Timeout => "timeout",
            Status::CompileError => "compile error",
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum PhaseState {
    #[default]
    Start,
    Done,
    Failed,
    #[serde(other)]
    Unknown,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Route {
    #[default]
    Warm,
    Cold,
    #[serde(other)]
    Unknown,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum WarmState {
    Start,
    Done,
    Requeue,
    #[serde(other)]
    Unknown,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ColdState {
    Queue,
    Start,
    Suite,
    Done,
    #[serde(other)]
    Unknown,
}

#[derive(Clone, Debug, Default, PartialEq, Deserialize)]
pub struct FileEntry {
    pub path: String,
    #[serde(default)]
    pub lang: String,
    #[serde(default)]
    pub text: String,
}

#[derive(Clone, Debug, Default, PartialEq, Deserialize)]
pub struct MutantEntry {
    pub id: i64,
    /// Index into the catalog's files, or -1 for a mutant with no source mapping.
    #[serde(default = "minus_one")]
    pub file: i64,
    /// `[start_line, start_col, end_line, end_col]`, 1-based, end column exclusive.
    #[serde(default)]
    pub span: Option<[u32; 4]>,
    #[serde(default)]
    pub op: String,
    #[serde(default)]
    pub symbol: String,
    #[serde(default)]
    pub replacement: Option<String>,
    #[serde(default)]
    pub route: Route,
    #[serde(default)]
    pub data: bool,
    #[serde(default)]
    pub location: Option<String>,
}

fn minus_one() -> i64 {
    -1
}

#[derive(Clone, Debug, Default, PartialEq, Deserialize)]
pub struct Verdict {
    pub id: i64,
    pub status: Status,
    #[serde(default)]
    pub killed_by: Option<String>,
    #[serde(default)]
    pub detail: Option<String>,
    /// How the verdict was reached, in the run's own words (mutato's provenance line).
    #[serde(default)]
    pub reason: Option<String>,
    #[serde(default)]
    pub elapsed_ms: Option<f64>,
}

#[derive(Clone, Debug, PartialEq, Deserialize)]
#[serde(tag = "ev", rename_all = "snake_case")]
pub enum Event {
    Hello {
        #[serde(default)]
        schema: u32,
        #[serde(default)]
        version: Option<String>,
        #[serde(default)]
        title: Option<String>,
        #[serde(default)]
        lanes: u32,
        #[serde(default)]
        cold_slots: u32,
    },
    Phase {
        name: String,
        #[serde(default)]
        state: PhaseState,
        #[serde(default)]
        detail: Option<String>,
    },
    Build {
        #[serde(default)]
        done: u32,
        #[serde(default)]
        total: u32,
        #[serde(default)]
        project: Option<String>,
    },
    Catalog {
        #[serde(default)]
        root: String,
        #[serde(default)]
        files: Vec<FileEntry>,
        #[serde(default)]
        mutants: Vec<MutantEntry>,
    },
    Suite {
        #[serde(default)]
        name: String,
        #[serde(default)]
        index: u32,
        #[serde(default)]
        count: u32,
        #[serde(default)]
        stage: Option<String>,
    },
    Coverage {
        #[serde(default)]
        done: u64,
        #[serde(default)]
        total: u64,
    },
    Covered {
        #[serde(default)]
        uncovered: Vec<i64>,
        #[serde(default)]
        covering: HashMap<String, u32>,
    },
    Baseline {
        #[serde(default)]
        green: bool,
        #[serde(default)]
        passed: u64,
        #[serde(default)]
        failed: u64,
        #[serde(default)]
        cases: u64,
    },
    Sweep {
        #[serde(default)]
        warm: u64,
        #[serde(default)]
        no_coverage: u64,
        #[serde(default)]
        cold: u64,
        #[serde(default)]
        cold_hard_kill_ms: Option<f64>,
    },
    Warm {
        lane: u32,
        id: i64,
        state: WarmState,
        #[serde(default)]
        status: Option<Status>,
        #[serde(default)]
        coop: bool,
        #[serde(default)]
        hard: bool,
    },
    Respawn {
        lane: u32,
    },
    Cold {
        id: i64,
        state: ColdState,
        #[serde(default)]
        status: Option<Status>,
    },
    Eta {
        left_ms: f64,
    },
    Note {
        #[serde(default)]
        text: String,
        #[serde(default)]
        warn: bool,
    },
    Verdicts {
        #[serde(default)]
        mutants: Vec<Verdict>,
    },
    Summary {
        #[serde(default)]
        score: Option<f64>,
        #[serde(default)]
        killed: u64,
        #[serde(default)]
        survived: u64,
        #[serde(default)]
        timeout: u64,
        #[serde(default)]
        no_coverage: u64,
        #[serde(default)]
        compile_error: u64,
        #[serde(default)]
        pending: u64,
    },
    End {
        #[serde(default)]
        exit_code: i32,
    },
    #[serde(other)]
    Unknown,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_a_warm_done_line() {
        let l = parse_line(r#"{"ev":"warm","ms":52400.5,"lane":3,"id":2101,"state":"done","status":"killed","coop":false,"hard":true}"#)
            .unwrap()
            .unwrap();
        assert_eq!(l.ms, 52400.5);
        assert_eq!(
            l.event,
            Event::Warm {
                lane: 3,
                id: 2101,
                state: WarmState::Done,
                status: Some(Status::Killed),
                coop: false,
                hard: true
            }
        );
    }

    #[test]
    fn unknown_events_fields_and_statuses_are_tolerated() {
        let l = parse_line(r#"{"ev":"telepathy","ms":1,"x":2}"#).unwrap().unwrap();
        assert_eq!(l.event, Event::Unknown);
        let l = parse_line(r#"{"ev":"note","ms":1,"text":"hi","colour":"red"}"#).unwrap().unwrap();
        assert_eq!(l.event, Event::Note { text: "hi".into(), warn: false });
        let l = parse_line(r#"{"ev":"cold","ms":1,"id":4,"state":"done","status":"exploded"}"#).unwrap().unwrap();
        assert_eq!(l.event, Event::Cold { id: 4, state: ColdState::Done, status: Some(Status::Unknown) });
    }

    #[test]
    fn blank_lines_are_skipped_and_garbage_is_an_error() {
        assert!(parse_line("   ").unwrap().is_none());
        assert!(parse_line("{not json").is_err());
    }

    #[test]
    fn a_mutant_without_a_file_is_unmapped() {
        let l =
            parse_line(r#"{"ev":"catalog","ms":0,"files":[],"mutants":[{"id":1,"op":"Arithmetic","route":"cold"}]}"#)
                .unwrap()
                .unwrap();
        let Event::Catalog { mutants, .. } = l.event else { panic!() };
        assert_eq!(mutants[0].file, -1);
        assert_eq!(mutants[0].route, Route::Cold);
    }
}
