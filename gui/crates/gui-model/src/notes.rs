//! The run's notes, read back into parts. mutato writes each as a line of prose (`  replay    : 371 kill(s) …
//! (1.7s of lane time)`), which the terminal's cards parse the same way (`CardNote` in `RunCards.cs`): a topic
//! label, a `!` for a warning, and further-indented lines that continue the note above.

/// The part of the run a note came from.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum Stage {
    #[default]
    Setup,
    Coverage,
    Sweep,
    Report,
}

impl Stage {
    pub const ALL: [Stage; 4] = [Stage::Setup, Stage::Coverage, Stage::Sweep, Stage::Report];

    pub fn label(self) -> &'static str {
        match self {
            Stage::Setup => "Setup",
            Stage::Coverage => "Coverage",
            Stage::Sweep => "Sweep",
            Stage::Report => "Report",
        }
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Note {
    pub ms: f64,
    pub stage: Stage,
    pub topic: String,
    /// What happened: the note's first clause.
    pub head: String,
    /// The rest of it: reasons, timings, what to pass instead.
    pub rest: String,
    /// Its continuation lines.
    pub more: Vec<String>,
    pub warn: bool,
}

impl Note {
    /// Reads `line`, which arrived during `stage`.
    pub fn parse(ms: f64, stage: Stage, line: &str, warn: bool) -> Note {
        let trimmed = line.trim();
        let text = trimmed.trim_start_matches(['!', ' ']);
        let (topic, text) = label(text).or_else(|| spaced(line)).unwrap_or_else(|| (borrowed(text), text.to_string()));
        // A build line's borrowed topic would read twice: "build  build up-to-date".
        let text = if topic == "build" { text.strip_prefix("build ").unwrap_or(&text).to_string() } else { text };
        let (head, rest) = split(&plurals(&text));
        // The sweep's plan (its budget, its cold runs, its lanes) is printed before the sweep starts.
        let planned = stage == Stage::Coverage && matches!(topic.as_str(), "budget" | "cold" | "lanes" | "memory");
        Note {
            ms,
            stage: if planned { Stage::Sweep } else { stage },
            topic: if topic.is_empty() { "note".into() } else { topic },
            head,
            rest,
            more: Vec::new(),
            warn: warn || trimmed.starts_with('!'),
        }
    }
}

/// Whether `line` continues the note above it: notes sit two spaces in, their continuations further.
pub fn is_continuation(line: &str) -> bool {
    line.starts_with("    ")
}

/// `topic : text`, where the topic is one or two words.
fn label(text: &str) -> Option<(String, String)> {
    let (topic, rest) = text.split_once(':')?;
    let body = rest.trim_start();
    let topic = topic.trim().trim_start_matches('-');
    let word = |w: &str| !w.is_empty() && w.chars().all(|c| c.is_alphanumeric() || "-._".contains(c));
    let words: Vec<&str> = topic.split(' ').collect();
    let ok = body.len() < rest.len() && !body.is_empty() && words.len() <= 2 && words.iter().all(|w| word(w));
    ok.then(|| (topic.to_string(), body.trim_end().to_string()))
}

/// `  topic   text`: the history line's form.
fn spaced(line: &str) -> Option<(String, String)> {
    let text = line.strip_prefix("  ").filter(|t| t.starts_with(|c: char| c.is_ascii_lowercase()))?;
    let (topic, body) = text.split_once("   ")?;
    let ok = !topic.contains(' ') && !body.trim().is_empty();
    ok.then(|| (topic.to_string(), body.trim().to_string()))
}

/// With no label, the first plain word of the first two: "58 cold full-suite runs …" files under "cold".
fn borrowed(text: &str) -> String {
    if text.starts_with("second unmutated pass") {
        return "recheck".into();
    }
    if text.starts_with("built ") {
        return "build".into();
    }
    let plain = |w: &&str| (3..=10).contains(&w.len()) && w.chars().all(char::is_alphabetic);
    text.split(' ').take(2).find(plain).unwrap_or_default().to_string()
}

/// "1 kill(s)" as "1 kill" and "371 kill(s)" as "371 kills", by the last whole number before it.
fn plurals(text: &str) -> String {
    let mut n = None;
    let mut out = String::with_capacity(text.len());
    for (i, word) in text.split(' ').enumerate() {
        if i > 0 {
            out.push(' ');
        }
        if let Ok(x) = word.replace(',', "").parse::<u64>() {
            n = Some(x);
        }
        out.push_str(&word.replace("(s)", if n == Some(1) { "" } else { "s" }));
    }
    out
}

/// A note's first clause, and the rest of it.
fn split(text: &str) -> (String, String) {
    let sentence =
        text.match_indices(". ").find(|(i, _)| text[i + 2..].starts_with(char::is_uppercase)).map(|(i, _)| (i, 2));
    let at = [" — ", "; ", " (", " · "]
        .iter()
        .filter_map(|sep| text.find(sep).map(|i| (i, sep.len())))
        .chain(sentence)
        .filter(|&(i, _)| i > 0)
        .min();
    let Some((i, len)) = at else { return (text.trim_end_matches('.').to_string(), String::new()) };
    let rest = text[i + len..].trim();
    // A bracket opened right after the first clause reads without it when it closes the note.
    let rest = if text[i..].starts_with(" (") {
        match rest.strip_suffix(')').filter(|r| !r.contains([')', '('])) {
            Some(inside) => inside.to_string(),
            None => format!("({rest}"),
        }
    } else {
        rest.to_string()
    };
    (text[..i].to_string(), rest)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn read(line: &str) -> Note {
        Note::parse(0.0, Stage::Coverage, line, false)
    }

    #[test]
    fn a_labelled_note_gives_its_topic_first_clause_and_rest() {
        let n = read(
            "  replay    : 371 kill(s) replayed their failing test with no mutant active in the same worker (1.7s of lane time)",
        );
        assert_eq!(n.topic, "replay");
        assert_eq!(n.head, "371 kills replayed their failing test with no mutant active in the same worker");
        assert_eq!(n.rest, "1.7s of lane time");
        let n = read("  host: vstest — in-process VSTest adapter (x.dll), serial execution");
        assert_eq!((n.topic.as_str(), n.head.as_str()), ("host", "vstest"));
        assert_eq!(n.rest, "in-process VSTest adapter (x.dll), serial execution");
        let n = read(
            "  --recheck: unmutated suite ran twice clean, no first-touch-only mutants. State a mutant leaves behind isn't covered",
        );
        assert_eq!(
            (n.topic.as_str(), n.head.as_str()),
            ("recheck", "unmutated suite ran twice clean, no first-touch-only mutants")
        );
        let n = read(
            "  budget    : + 0.00 ms/test (coverage pass: 180 ms) — clamped: they sum past the wall (in parallel)",
        );
        assert_eq!(
            n.rest, "(coverage pass: 180 ms) — clamped: they sum past the wall (in parallel)",
            "brackets stay balanced"
        );
    }

    #[test]
    fn a_note_without_a_label_borrows_one() {
        let n = read("  build up-to-date in 1.3s — reused instrumented X.dll");
        assert_eq!((n.topic.as_str(), n.head.as_str()), ("build", "up-to-date in 1.3s"));
        let n = read("  built + instrumented in 6.4s -> X.dll");
        assert_eq!((n.topic.as_str(), n.head.as_str()), ("build", "built + instrumented in 6.4s -> X.dll"));
        let n = read("  1 cold full-suite run(s), up to 8 at a time");
        assert_eq!((n.topic.as_str(), n.head.as_str()), ("cold", "1 cold full-suite run, up to 8 at a time"));
        assert_eq!(n.stage, Stage::Sweep, "the sweep's plan belongs to the sweep");
        let n = read("  history   12 mutant(s) → .mutato/history.json");
        assert_eq!((n.topic.as_str(), n.head.as_str()), ("history", "12 mutants → .mutato/history.json"));
        let n = read("  second unmutated pass (recheck; --no-recheck skips it): re-running the suite …");
        assert_eq!((n.topic.as_str(), n.head.as_str()), ("recheck", "second unmutated pass"));
        assert_eq!(read("  → 4").topic, "note");
    }

    #[test]
    fn a_bang_warns_and_a_lane_is_a_topic() {
        let n = read("  ! lane 3: worker recycled — it held 2 GB");
        assert!(n.warn);
        assert_eq!((n.topic.as_str(), n.head.as_str(), n.rest.as_str()), ("lane 3", "worker recycled", "it held 2 GB"));
        assert_eq!(read("  tests load C:\\x\\y.dll").topic, "tests", "a path's colon is no label");
    }
}
