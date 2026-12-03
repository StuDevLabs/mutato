//! Replays the feeds recorded from real `mutato --gui-feed` runs and checks the model's tally against the
//! run's own summary line. A writer change that the reader misreads shows up here first.

use gui_model::{RunModel, parse_line};

fn replay(name: &str) -> RunModel {
    let path = format!("{}/../../feeds/{name}", env!("CARGO_MANIFEST_DIR"));
    let text = std::fs::read_to_string(&path).unwrap_or_else(|e| panic!("{path}: {e}"));
    let mut model = RunModel::new();
    for (n, raw) in text.lines().enumerate() {
        match parse_line(raw) {
            Ok(Some(line)) => model.apply(line),
            Ok(None) => {}
            Err(e) => panic!("{name}:{}: {e:?}", n + 1),
        }
    }
    model.eof();
    model
}

/// The `lanes` its `hello` line planned.
fn first_lane_count(name: &str) -> usize {
    let path = format!("{}/../../feeds/{name}", env!("CARGO_MANIFEST_DIR"));
    let text = std::fs::read_to_string(path).unwrap();
    let hello: serde_json::Value = serde_json::from_str(text.lines().next().unwrap()).unwrap();
    hello["lanes"].as_u64().unwrap() as usize
}

fn check(name: &str) {
    let m = replay(name);
    let summary = m.summary.expect("the feed ends with a summary");
    let t = m.tally();
    assert!(m.finished(), "{name}: the run is finished");
    assert_eq!(m.bad_lines, 0, "{name}: every line reads");
    assert_eq!((t.pending, t.running), (0, 0), "{name}: nothing left open");
    // The summary's `killed` counts timeouts in, as the score does.
    assert_eq!((t.killed + t.timeout) as u64, summary.killed, "{name}: killed");
    assert_eq!(t.survived as u64, summary.survived, "{name}: survived");
    assert_eq!(t.no_coverage as u64, summary.no_coverage, "{name}: no coverage");
    assert_eq!(t.compile_error as u64, summary.compile_error, "{name}: compile errors");
    let planned = first_lane_count(name);
    assert!(m.lanes.len() <= planned, "{name}: {} lanes shown, {planned} planned", m.lanes.len());
    assert!(m.files.iter().all(|f| f.unmapped || !f.text.is_empty()), "{name}: every file has its source");
}

#[test]
fn sample_feed_matches_its_summary() {
    check("sample.feed.jsonl");
}

#[test]
fn html2markdown_feed_matches_its_summary() {
    check("html2markdown.feed.jsonl");
}
