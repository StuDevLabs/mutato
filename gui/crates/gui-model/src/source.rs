//! Where feed lines come from: mutato on stdin, a recorded file replayed at some speed, or a synthetic run.
//! Each source runs on a thread of its own and drops parsed lines into an [`Inbox`]; the window drains it once
//! a frame. A waker thread coalesces wake-ups to one per frame, so a burst of thousands of verdicts costs the
//! UI one commit, not thousands.

use std::io::BufRead;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use crate::feed::{Line, parse_line};

/// Lines read but not yet applied, shared between a source thread and the UI.
#[derive(Default)]
pub struct Inbox {
    lines: Mutex<Vec<Line>>,
    bad: Mutex<u32>,
    dirty: AtomicBool,
    eof: AtomicBool,
}

impl Inbox {
    pub fn new() -> Arc<Inbox> {
        Arc::new(Inbox::default())
    }

    pub fn push(&self, line: Line) {
        self.lines.lock().unwrap().push(line);
        self.dirty.store(true, Ordering::Release);
    }

    fn bad_line(&self) {
        *self.bad.lock().unwrap() += 1;
    }

    pub fn close(&self) {
        self.eof.store(true, Ordering::Release);
        self.dirty.store(true, Ordering::Release);
    }

    /// Everything that arrived since the last drain, how many lines didn't parse, and whether the source
    /// has ended.
    pub fn drain(&self) -> (Vec<Line>, u32, bool) {
        let lines = std::mem::take(&mut *self.lines.lock().unwrap());
        let bad = std::mem::take(&mut *self.bad.lock().unwrap());
        (lines, bad, self.eof.load(Ordering::Acquire))
    }
}

/// Starts the thread that wakes the UI at most once per `frame` while lines are arriving, and once more after
/// the source ends.
pub fn spawn_waker(inbox: Arc<Inbox>, frame: Duration, wake: impl Fn() + Send + 'static) {
    std::thread::Builder::new()
        .name("feed-waker".into())
        .spawn(move || {
            loop {
                std::thread::sleep(frame);
                if inbox.dirty.swap(false, Ordering::AcqRel) {
                    wake();
                }
                if inbox.eof.load(Ordering::Acquire) && !inbox.dirty.load(Ordering::Acquire) {
                    wake();
                    return;
                }
            }
        })
        .expect("spawn feed waker");
}

/// Reads feed lines from `reader` on a thread of its own. With `speed`, lines are released at their `ms` divided
/// by it (a replay at 4x); without, as fast as they arrive (stdin, or an instant replay).
pub fn spawn_reader(reader: impl BufRead + Send + 'static, inbox: Arc<Inbox>, speed: Option<f64>) {
    std::thread::Builder::new()
        .name("feed-reader".into())
        .spawn(move || {
            let start = Instant::now();
            for line in reader.lines() {
                let Ok(line) = line else { break };
                match parse_line(&line) {
                    Ok(Some(line)) => {
                        // A time that isn't one (negative, NaN, past what an Instant holds) is released at once
                        // rather than panicking the reader, which would leave the inbox never closed.
                        if let Some(due) = speed
                            .filter(|s| *s > 0.0)
                            .and_then(|speed| Duration::try_from_secs_f64(line.ms / 1000.0 / speed).ok())
                            .and_then(|d| start.checked_add(d))
                        {
                            let now = Instant::now();
                            if due > now {
                                std::thread::sleep(due - now);
                            }
                        }
                        inbox.push(line);
                    }
                    Ok(None) => {}
                    Err(_) => inbox.bad_line(),
                }
            }
            inbox.close();
        })
        .expect("spawn feed reader");
}

/// Feeds a synthetic run of `mutants` mutants over `files` files, paced in real time: the stress test for the map
/// and a way to see the window without running mutato.
pub fn spawn_demo(mutants: usize, inbox: Arc<Inbox>, speed: f64) {
    std::thread::Builder::new()
        .name("feed-demo".into())
        .spawn(move || {
            let start = Instant::now();
            for line in crate::demo::run(mutants) {
                let due = start + Duration::from_secs_f64(line.ms / 1000.0 / speed.max(0.01));
                let now = Instant::now();
                if due > now {
                    std::thread::sleep(due - now);
                }
                inbox.push(line);
            }
            inbox.close();
        })
        .expect("spawn demo feed");
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_reader_parses_lines_counts_garbage_and_closes() {
        for speed in [None, Some(1000.0)] {
            reads_two_lines_and_one_bad(
                "{\"ev\":\"note\",\"ms\":1,\"text\":\"a\"}\n\nnope\n{\"ev\":\"end\",\"ms\":2,\"exit_code\":0}\n",
                speed,
            );
        }
    }

    #[test]
    fn a_paced_replay_survives_a_time_that_isnt_one() {
        reads_two_lines_and_one_bad(
            "{\"ev\":\"note\",\"ms\":-5,\"text\":\"a\"}\nnope\n{\"ev\":\"end\",\"ms\":1e300,\"exit_code\":0}\n",
            Some(1.0),
        );
    }

    fn reads_two_lines_and_one_bad(text: &str, speed: Option<f64>) {
        let inbox = Inbox::new();
        spawn_reader(std::io::Cursor::new(text.as_bytes().to_vec()), inbox.clone(), speed);
        let deadline = Instant::now() + Duration::from_secs(5);
        let mut got = Vec::new();
        let mut bad = 0;
        loop {
            let (lines, b, eof) = inbox.drain();
            got.extend(lines);
            bad += b;
            if eof {
                let (lines, b, _) = inbox.drain();
                got.extend(lines);
                bad += b;
                break;
            }
            assert!(Instant::now() < deadline);
            std::thread::sleep(Duration::from_millis(1));
        }
        assert_eq!(got.len(), 2);
        assert_eq!(bad, 1);
    }
}
